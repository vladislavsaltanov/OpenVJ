using System.Diagnostics;
using System.Globalization;
using OpenVJ.Control.Banks;
using OpenVJ.Control.Commands;
using OpenVJ.Control.Midi;
using OpenVJ.Control.Transport;
using OpenVJ.Core.Capture;
using OpenVJ.Core.Inference;
using OpenVJ.Core.Modulation;
using OpenVJ.Core.Scene;
using OpenVJ.Effects;
using OpenVJ.Audio;
using OpenVJ.Platform.Contract;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// Owns the GPU object graph for one native viewport (swapchain -> backend -> capture rig -> render loop) and
/// tears it down in reverse order. Lives outside MainWindow.axaml.cs so the UI file never names a backend type.
/// </summary>
internal sealed class ViewportSession : IDisposable
{
    private const int RenderProgressIntervalMilliseconds = 250;

    private readonly IPlatformRig _rig;
    private readonly TimeProvider _time;
    private readonly Func<AppSettings> _settingsLoader;
    private readonly IRenderHost _host;
    private readonly IEngineRenderBackend _backend;
    private readonly ICaptureRig _capture;
    // Mask bus: created through the rig, consumed by the render loop; null when ORT or the model is unavailable.
    private readonly IMaskSource? _mask;
    private readonly SceneRenderer _scene;
    private readonly SpectrumAnalyzer _analyzer;
    private readonly AudioStreamRegistry _audioRegistry = new();
    private readonly AudioOutputMixer _outputMixer = new();
    private readonly IAudioStreamHost? _audioStreams;
    private readonly IAudioMonitorOutput? _audioMonitor;
    private readonly MidiModulationInput _midiInput = new();
    private readonly ControlRouter _controlRouter = new();
    private readonly IMidiAdapter? _midi;
    private readonly object _recordGate = new();
    private readonly object _fileOpenGate = new();
    private readonly IAudioCapture _audio;
    private IVideoEncoder? _encoder;
    private volatile bool _recordingStopping;
    private CancellationTokenSource? _activeFileOpenCts;
    private long _fileOpenGeneration;
    private IVideoSource? _fileSource;
    private IAudioFileSource? _fileAudio;
    private IMediaPlayback? _playback;
    private string? _filePath;
    private long _sinkCalls;
    private volatile bool _offlineArmed;
    private readonly EffectRegistry _registry;
    private readonly RenderLoop _loop;
    private string _target = string.Empty;
    private string _lastRecordingSummary = string.Empty;
    private string? _lastRecordingNote;
    private long _finalWrittenFrames;
    private long _finalDroppedFrames;
    private long _finalWriteFailures;
    private string? _finalEncoderName;
    private string? _finalCodecConfiguration;
    private string? _finalPipelineStats;
    private bool _disposed;

    public ViewportSession(IPlatformRig rig, Action<FrameMetrics> onMetrics, TimeProvider? timeProvider = null,
        Func<AppSettings>? settingsLoader = null)
    {
        ArgumentNullException.ThrowIfNull(rig);
        ArgumentNullException.ThrowIfNull(onMetrics);

        // The composition root owns the swapchain/backend/capture rig over one GPU universe (spec §1); the session
        // only drives them and disposes the rig last.
        _rig = rig;
        _time = timeProvider ?? TimeProvider.System;
        _settingsLoader = settingsLoader ?? (() => AppSettingsStore.Load());
        Commands = new CommandQueue(_time);
        _host = rig.Host;
        _backend = rig.Backend;
        _capture = rig.Capture;
        _mask = rig.CreateMaskSource();

        IEffectHost host = new EffectHost(_backend);

        // One catalog registry for the live scene and, later, the palette: both must describe the same effects.
        IReadOnlyList<IEffect> declarations = EffectCatalog.CreateAll(host);
        EffectRegistry registry = new();
        foreach (IEffect declared in declarations)
            registry.Register(declared);
        _registry = registry;
        EffectCatalog.Prewarm(host, declarations); // broken shaders are logged here, not on first use in a bank

        // Startup chain: Camera 1 -> fx.dither -> Output; a graph with no picture shows a dark background.
        _scene = new SceneRenderer(_backend, host, registry);
        _scene.SetScene(SceneRenderer.DefaultScene);

        // Audio reactivity & output playback (spec §13): keyed per-stream analyzers live in _audioRegistry,
        // while _outputMixer routes audio reaching any enabled Output node to speakers and VU telemetry.
        _analyzer = new SpectrumAnalyzer();
        _audioStreams = _rig.CreateAudioStreamHost(_audioRegistry, _outputMixer);
        _audioMonitor = _rig.CreateAudioMonitorOutput(_outputMixer);
        _audioMonitor?.Start();
        IModulationInput audioInput = new AudioModulationInput(_audioRegistry, _analyzer);

        // MIDI in (spec §12.5): WinMM carries Note/CC/PC byte-identically to MIDI 2.0 for this model. A machine
        // without a controller, or a driver that refuses to open, leaves the MIDI sources silent.
        _midi = Environment.GetEnvironmentVariable("OPENVJ_NO_MIDI") is null ? _rig.CreateMidiAdapter() : null;
        _scene.SetModulationInput(_midi is { IsRunning: true }
            ? new CompositeModulationInput(audioInput, _midiInput)
            : audioInput);
        _audio = _rig.CreateAudioCapture(_analyzer);
        _audio.Start();

        _loop = new RenderLoop(_host, _backend, onMetrics, _capture.Source, _mask,
            _scene, Commands, _analyzer, _midi?.Input, _midiInput, _controlRouter,
            kind => MidiShellAction?.Invoke(kind),
            _rig.CreateMonitorOutput,
            _time,
            assetDecoder: _rig.Assets,
            captureRig: _capture,
            audioStreamHost: _audioStreams,
            outputMixer: _outputMixer,
            framePacer: _rig.CreateFramePacer());

        // Measurement harness (spec §17.1.4): OPENVJ_STRESS=1 arms the DoD chain for automated runs,
        // exactly like OPENVJ_METRICS_STDOUT does for the metrics echo. F9 stays the interactive toggle.
        if (Environment.GetEnvironmentVariable("OPENVJ_STRESS") is not null)
            _loop.ToggleStress();

        _loop.Start();

        // Probe harness (spec §10.2): OPENVJ_RECORD_SECONDS=N records N seconds from startup and prints the file,
        // so an automated run proves the encoder end to end without a click.
        if (int.TryParse(Environment.GetEnvironmentVariable("OPENVJ_RECORD_SECONDS"), out int recordSeconds)
            && recordSeconds > 0)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    // The harness starts with the app, so it waits for the first layout: the viewport is 1x1 until
                    // Avalonia measures it, and a recording of a 1x1 surface is not a test of anything.
                    for (int attempt = 0; attempt < 60 && _host.Width < 16; attempt++)
                        await Task.Delay(50).ConfigureAwait(false);

                    // When a preset harness is also armed it must land first, or the take records the default scene.
                    if (Environment.GetEnvironmentVariable("OPENVJ_PRESET") is { Length: > 0 })
                        await Task.Delay(2_000).ConfigureAwait(false);

                    string path = StartRecording();
                    (int recordWidth, int recordHeight) = _loop.OutputSize;
                    IVideoEncoder? recorder = _encoder;
                    Console.WriteLine($"[record] started {path} ({recordWidth}x{recordHeight})"
                        + $" via {recorder?.EncoderName ?? "CPU readback"}"
                        + $" codec={recorder?.CodecConfiguration ?? "n/a"}");

                    // Per-second counters locate a dead encoder: a crash before the first write is a Start
                    // problem, a flat FramesWritten is a rejected input type, a late crash is a lifetime bug.
                    long recordLogStart = _time.GetTimestamp();
                    for (int second = 1; second <= recordSeconds; second++)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                        IVideoEncoder? active = _encoder;
                        Console.WriteLine($"[record] t={_time.GetElapsedTime(recordLogStart).TotalSeconds:F1}s pulled={_loop.RecordedFrames}"
                            + $" written={active?.FramesWritten ?? 0}"
                            + $" audio={active?.AudioSamplesWritten ?? 0}"
                            + $" failed={active?.WriteFailures ?? 0}"
                            + $" isRecording={IsRecording}"
                            + $" first={active?.FirstFailure ?? "none"}");
                    }

                    int frames = _loop.RecordedFrames;
                    IVideoEncoder? recorded = _encoder;
                    Console.WriteLine("[record] finalizing...");
                    await StopRecordingAsync().ConfigureAwait(false);
                    long failed = recorded?.WriteFailures ?? 0;
                    string? finalize = recorded?.FinalizeFailure ?? recorded?.FirstFailure;
                    long written = recorded?.FramesWritten ?? 0;
                    long audioWritten = recorded?.AudioSamplesWritten ?? 0;
                    Console.WriteLine($"[record] stopped after {frames} frames,"
                        + $" written={written} audio={audioWritten} failed={failed}"
                        + $" finalize={finalize ?? "ok"}");
                }
                catch (Exception exception)
                {
                    Console.WriteLine($"[record] failed: {exception.GetType().Name}: {exception.Message}"
                        + $" (out {_loop.OutputSize.Width}x{_loop.OutputSize.Height})");
                }
            });
        }

        // Harness (spec §10.3): OPENVJ_RENDER_FILE=<path> imports the file and renders it headless at startup, so the
        // offline pass is provable without a click. The output path and the frame count are printed.
        if (Environment.GetEnvironmentVariable("OPENVJ_RENDER_FILE") is { Length: > 0 } renderPath)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    for (int attempt = 0; attempt < 60 && _host.Width < 16; attempt++)
                        await Task.Delay(50).ConfigureAwait(false);

                    // The decoder is created inside the render, already in offline mode, and travels with the pass; the
                    // scene still comes from the shell so the render runs the graph the user sees.
                    _loop.RequestScene(SceneRenderer.CreateFileScene(renderPath));
                    (string path, long frames, long written, long failed, string? error) = await RenderFileAsync(
                        onProgress: text => Console.WriteLine($"[render] {text}"),
                        sourcePath: renderPath).ConfigureAwait(false);
                    Console.WriteLine($"[render] path={path} frames={frames} written={written} failed={failed} sinks={Interlocked.Read(ref _sinkCalls)} error={error ?? "none"}");
                }
                catch (Exception exception)
                {
                    Console.WriteLine($"[render] failed: {exception.GetType().Name}: {exception.Message}");
                }
            });
        }

        // Probe harness (spec §9.1): OPENVJ_OPEN_FILE=<path> imports a file at startup, so an automated run proves
        // the decode path with a pixel probe instead of a click. A file that cannot be decoded keeps the camera.
        if (Environment.GetEnvironmentVariable("OPENVJ_OPEN_FILE") is { Length: > 0 } filePath)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await OpenFileAsync(filePath).ConfigureAwait(false);
                    _loop.RequestScene(SceneRenderer.CreateFileScene(filePath));

                    // Harness: the decoder reports only through Trace, so its counters are printed once the file had time
                    // to decode. copied=0 with noTexture>0 means the reader is not delivering D3D11 buffers.
                    IVideoSource? opened = _fileSource;
                    await Task.Delay(3000).ConfigureAwait(false);
                    Console.WriteLine($"[file] {Path.GetFileName(filePath)} {opened?.Describe() ?? "disposed"}");
                }
                catch (Exception exception)
                {
                    // Harness: a silent Trace is useless in an automated run, so the reason is printed.
                    Console.WriteLine($"[file] import failed, keeping the camera: {exception.GetType().Name}: {exception.Message}");
                }
            });
        }

        // Harness: OPENVJ_PRESET=<path> loads a scene/3 preset at startup, so automated GPU profiling
        // (PIX timing captures) can drive a chosen scene without UI clicks.
        if (Environment.GetEnvironmentVariable("OPENVJ_PRESET") is { Length: > 0 } presetPath)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    for (int attempt = 0; attempt < 60 && _host.Width < 16; attempt++)
                        await Task.Delay(50).ConfigureAwait(false);

                    string json = await File.ReadAllTextAsync(presetPath).ConfigureAwait(false);
                    var preset = OpenVJ.Core.Presets.ScenePresetSerializer.Deserialize(json);
                    _loop.RequestPreset(preset);
                    Console.WriteLine($"[preset] loaded {presetPath} id={preset.Id} nodes={preset.Graph.Nodes.Count}");
                }
                catch (Exception exception)
                {
                    Console.WriteLine($"[preset] load failed: {exception.GetType().Name}: {exception.Message}");
                }
            });
        }

        string configuredFolder = RecordingFolderFor(_settingsLoader().Ffmpeg.RecordDirectory);
        _pendingRecovery.AddRange(RecordingRecovery.Scan(configuredFolder));
        string videosFolder = RecordingFolderFor(null);
        if (!string.Equals(configuredFolder, videosFolder, StringComparison.OrdinalIgnoreCase))
            _pendingRecovery.AddRange(RecordingRecovery.Scan(videosFolder));
        if (_pendingRecovery.Count > 0)
            Console.WriteLine($"[record] found {_pendingRecovery.Count} unfinished ffmpeg take(s) to recover");
    }

    public void RequestResize(int width, int height) => _loop.RequestResize(width, height);

    /// <summary>
    /// [Command] Producer end of the control queue: the UI thread and, later, the MIDI callback post here, and the
    /// render loop drains at the frame boundary (spec §2.3.5).
    /// </summary>
    public CommandQueue Commands { get; }

    /// <summary>[Query] Render-thread asset session for <c>gen.image</c> and <c>gen.video_loop</c> status tracking.</summary>
    public AssetSession Assets => _loop.Assets;

    /// <summary>
    /// [Query] Node mini-preview hand-off (Track 4): the canvas publishes the ids it wants, the render thread
    /// fills the slots, and the UI timer copies the bytes into the card bitmaps.
    /// </summary>
    public NodePreviewStore NodePreviews => _loop.Previews;

    /// <summary>[Query] Palette hover-preview hand-off: the browser publishes the hovered effect id, the render
    /// thread fills the slot by running that effect over the current input frame.</summary>
    public NodePreviewStore PalettePreviews => _loop.PalettePreviews;

    /// <summary>[Query] Declarations the session registered; the palette lists exactly what the engine can run.</summary>
    public IReadOnlyList<IEffect> Effects => _registry.All;

    /// <summary>[Query] The clock every tempo-dependent consumer reads; the UI mirrors BPM and beat state from it.</summary>
    public ITransportClock Transport => _scene.Transport;

    /// <summary>[Query] Bank grid in slot order, so a pad index is a bank index.</summary>
    public IReadOnlyList<SceneBank> Banks => _scene.Banks;

    /// <summary>[Query] Deck the shell edits and the canvas draws.</summary>
    public Deck EditDeck => _scene.EditDeck;

    /// <summary>[Query] Live scene graph currently held on <paramref name="deck"/>.</summary>
    public SceneGraph GraphOf(Deck deck) => _scene.GraphOf(deck);

    /// <summary>[Query] Frame-boundary MIDI control router for MIDI Learn and <c>OpenVJ.map/1</c> bindings.</summary>
    public IControlRouter ControlRouter => _controlRouter;

    /// <summary>Shell callback invoked when a MIDI binding triggers a shell-level toggle (record or pause).</summary>
    public Action<OpenVJ.Core.Midi.ControlTargetKind>? MidiShellAction { get; set; }

    /// <summary>
    /// [Command] UI thread: replaces the edited deck's modulation table (shared sources + routes). The engine applies
    /// the immutable lists at the next frame boundary; an address that names nothing is dropped there.
    /// </summary>
    public void SetModulation(IReadOnlyList<ModSource> sources, IReadOnlyList<ModRoute> routes)
        => _scene.SetModulation(sources, routes);

    /// <summary>[Command] Freezes or resumes the frame loop; the last presented frame stays on screen meanwhile.</summary>
    public void SetPaused(bool paused) => _loop.Paused = paused;

    /// <summary>[Command] Pauses non-recording rendering and UI telemetry while the host window or display is inactive.</summary>
    public void SetDisplaySuspended(bool suspended) => _loop.DisplaySuspended = suspended;

    /// <summary>[Query] True while the platform encoder holds an open take; the shell labels the record button from it.</summary>
    public bool IsRecording => _encoder is { IsRecording: true };

    /// <summary>[Query] Frames the encoder accepted since the recording started.</summary>
    public int RecordedFrames => _loop.RecordedFrames;

    /// <summary>[Command] Enables or disables rolling p95 auto-degradation (spec §15.2).</summary>
    public bool AutoDegradeEnabled
    {
        get => _loop.AutoDegradeEnabled;
        set => _loop.AutoDegradeEnabled = value;
    }

    /// <summary>[Command] While recording, present the preview/monitor every 4th frame to spare Present/vsync time.</summary>
    public bool ThrottlePreviewOnRecord
    {
        get => _loop.ThrottlePreviewOnRecord;
        set => _loop.ThrottlePreviewOnRecord = value;
    }

    /// <summary>[Query] Label describing the actually applied degrade path (recording bypasses half-res).</summary>
    public string EffectiveDegradeLabel => _loop.EffectiveDegradeLabel;

    /// <summary>[Query] Recording frames written by the active encoder (falls back to the last take after stop).</summary>
    public long RecordingWrittenFrames => _encoder?.FramesWritten ?? _finalWrittenFrames;

    /// <summary>[Query] Recording frames dropped by the active encoder (falls back to the last take after stop).</summary>
    public long RecordingDroppedFrames => _encoder?.FramesDropped ?? _finalDroppedFrames;

    /// <summary>[Query] Recording write failures reported by the active encoder (last take after stop).</summary>
    public long RecordingWriteFailures => _encoder?.WriteFailures ?? _finalWriteFailures;

    /// <summary>[Query] Active encoder's live pipeline timing summary, or last take's snapshot after stop.</summary>
    public string? RecordingPipelineStats => _encoder?.PipelineStats ?? _finalPipelineStats;

    /// <summary>[Query] Active encoder name, or last take's encoder after stop.</summary>
    public string? RecordingEncoderName => _encoder?.EncoderName ?? _finalEncoderName;

    /// <summary>[Query] Active encoder configuration summary, or last take's after stop.</summary>
    public string? RecordingCodecConfiguration => _encoder?.CodecConfiguration ?? _finalCodecConfiguration;

    /// <summary>[Query] Hardware render adapters the rig enumerated for the Settings picker.</summary>
    public IReadOnlyList<RenderAdapterInfo> RenderAdapters => _rig.RenderAdapters;

    /// <summary>[Query] The adapter the live device was created on (after any startup fallback).</summary>
    public RenderAdapterInfo? SelectedRenderAdapter => _rig.SelectedRenderAdapter;

    /// <summary>[Query] Startup fallback explanation for a saved adapter preference, when it was not honored.</summary>
    public string? AdapterFallbackWarning => _rig.AdapterFallbackWarning;

    /// <summary>[Query] Non-blocking snapshot of subsystem status for the Settings panel.</summary>
    public SessionDiagnostics GetDiagnostics()
    {
        SourceInfo src = _capture.Source.Info;
        string capture = $"{src.Label} {src.Width}x{src.Height} @ {src.Fps:0} fps";
        string mask = _mask is null
            ? "Недоступна (модель не загружена)"
            : $"{_mask.Backend.Provider} · {_mask.Backend.Hertz:0} Hz";
        string audio = _audio.IsRunning ? "WASAPI loopback активен" : "Недоступен (нет loopback)";
        string midi = _midi is { IsRunning: true } adapter
            ? $"{adapter.Describe()} ({_controlRouter.Bindings.Count} привязок)"
            : "Не подключен";
        string quality = _loop.EffectiveDegradeLabel.Length == 0 ? "Полное качество" : _loop.EffectiveDegradeLabel;
        string file = _filePath is null ? "Нет" : Path.GetFileName(_filePath);
        return new SessionDiagnostics(capture, mask, audio, midi, quality, file);
    }

    /// <summary>
    /// [Command] Starts an H.264 recording of the presented frames (spec §10.2). The platform encoder draws the
    /// composite a second time into an encoder-owned texture and records it through the zero-copy hardware MFT,
    /// falling back to the pinned-readback writer when this machine has no usable hardware encoder (invariant 2
    /// degrade). Throws when neither path starts, so the shell can report it.
    /// </summary>
    public string StartRecording(string? path = null, int fps = 0, bool offlineTimestamps = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_recordingStopping)
            throw new InvalidOperationException("Предыдущая запись ещё финализируется.");
        if (_encoder is { IsRecording: true })
            return _target;

        AppSettings settings = _settingsLoader();
        bool ffmpegEngaged = string.Equals(settings.Ffmpeg.Backend, "ffmpeg", StringComparison.OrdinalIgnoreCase);
        string target = path ?? DefaultRecordingPath(
            ffmpegEngaged ? "." + NormalizeContainer(settings.Ffmpeg.Container) : ".mp4",
            settings.Ffmpeg.RecordDirectory);
        // The viewport is 1x1 until Avalonia lays it out; encoding that would either fail in MF or record a speck.
        if (_host.Width < 16 || _host.Height < 16)
            throw new InvalidOperationException("Виджет ещё не разложен: запись можно начать после первого кадра.");
        if (!offlineTimestamps && _loop.Paused)
            throw new InvalidOperationException("Снимите рендер с паузы перед началом записи.");

        string? directory = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        // The bank's Output node owns the resolution: the encoder records the graph frame, not the window. H.264
        // 4:2:0 halves chroma on both axes, so an odd side is cropped by one pixel; the copy subresource follows.
        (int outputWidth, int outputHeight) = _loop.OutputSize;
        int width = outputWidth & ~1;
        int height = outputHeight & ~1;
        if (width < 16 || height < 16)
            throw new InvalidOperationException("Выход ещё не готов: запись можно начать после первого кадра.");
        int nominalFps = fps > 0 ? fps : _loop.OutputFps > 0 ? _loop.OutputFps : 60;

        // The track travels with the take: live records the routed Output bus (only audio reaching an enabled Output
        // node with its audio toggle on — never the global loopback analyzer tap), an offline pass the file's track.
        // Either may be absent, and a null track degrades the take to video only (invariant 8).
        AudioTrackOptions? audio = offlineTimestamps
            ? _fileAudio?.Format
            : _outputMixer.HasOutputRoutes
                ? new AudioTrackOptions(AudioOutputMixer.SampleRate, AudioOutputMixer.Channels, 16)
                : null;

        int builtinBitrateKbps = settings.Ffmpeg.BitrateKbps > 0
            ? Math.Clamp(settings.Ffmpeg.BitrateKbps, 500, 200_000)
            : 12_000;
        IVideoEncoder CreateBuiltin()
        {
            IVideoEncoder builtin = _rig.CreateVideoEncoder(preferHardware: !offlineTimestamps, builtinBitrateKbps);
            try
            {
                builtin.Start(target, width, height, nominalFps, audio);
                return builtin;
            }
            catch
            {
                builtin.Dispose();
                throw;
            }
        }

        int captureWidth = width;
        int captureHeight = height;
        IVideoEncoder encoder;
        string? fallbackNote = null;
        string? ffmpegPath = ffmpegEngaged ? FfmpegLocator.ResolvePath(settings.Ffmpeg.PathOverride) : null;
        if (ffmpegEngaged && ffmpegPath is not null)
        {
            string? version = FfmpegLocator.GetVersion(ffmpegPath);
            int major = FfmpegLocator.ParseMajorVersion(version);
            Trace.WriteLine($"[record] ffmpeg {version ?? "?"} ({ffmpegPath})");
            if (major >= 0 && major < FfmpegLocator.MinMajorVersion)
            {
                fallbackNote = $"ffmpeg версии {major} ниже минимальной ({FfmpegLocator.MinMajorVersion}), Built-in (Media Foundation)";
                ffmpegPath = null;
            }
        }

        if (ffmpegEngaged && ffmpegPath is null)
        {
            fallbackNote ??= "ffmpeg не найден, Built-in (Media Foundation)";
            encoder = CreateBuiltin();
        }
        else if (ffmpegEngaged && ffmpegPath is not null)
        {
            FfmpegSettings ffmpeg = settings.Ffmpeg;
            int recordWidth = ffmpeg.RecordWidth > 0 ? ffmpeg.RecordWidth & ~1 : width;
            int recordHeight = ffmpeg.RecordHeight > 0 ? ffmpeg.RecordHeight & ~1 : height;
            // The offline pass walks the source at its own frame rate, so the encoder rate must match it
            // instead of the live RecordFps override.
            int recordFps = offlineTimestamps
                ? nominalFps
                : ffmpeg.RecordFps > 0 ? ffmpeg.RecordFps : nominalFps;
            FfmpegVideoOptions options = ToFfmpegOptions(ffmpeg, ffmpegPath);
            if (offlineTimestamps)
                options = options with { Offline = true };

            IVideoEncoder? ffmpegEncoder = null;
            try
            {
                ffmpegEncoder = _rig.CreateFfmpegVideoEncoder(options);
                if (ffmpegEncoder is null)
                {
                    fallbackNote = "ffmpeg-бэкенд недоступен на этом риге, Built-in (Media Foundation)";
                    encoder = CreateBuiltin();
                }
                else
                {
                    ffmpegEncoder.Start(target, recordWidth, recordHeight, recordFps, audio);
                    captureWidth = recordWidth;
                    captureHeight = recordHeight;
                    encoder = ffmpegEncoder;
                }
            }
            catch (Exception failure) when (ffmpegEncoder is not null)
            {
                fallbackNote = $"ffmpeg недоступен ({failure.Message}), Built-in (Media Foundation)";
                ffmpegEncoder.Dispose();
                encoder = CreateBuiltin();
            }
        }
        else
        {
            encoder = CreateBuiltin();
        }

        _encoder = encoder;
        _target = target;
        _lastRecordingNote = fallbackNote ?? encoder.EncoderName;
        _finalWrittenFrames = 0;
        _finalDroppedFrames = 0;
        _finalWriteFailures = 0;
        _finalEncoderName = null;
        _finalCodecConfiguration = null;
        _finalPipelineStats = null;

        // One PCM buffer per take and one pending offline block: the sink must not allocate per frame.
        long audioFrames = 0;
        byte[] pcmBuffer = new byte[32 * 1024];
        ReadOnlyMemory<byte> pending = default;
        long pendingTs = 0;
        bool hasPending = false;
        bool outputTapArmed = false;
        long offlineFrame = 0;

        // Timestamps come from the monotonic clock, not the declared 60 fps: the loop runs faster than the encoder's
        // nominal rate, and stamping per presented frame would stretch a 5 s take into a longer movie.
        long recordStartTimestamp = _time.GetTimestamp();
        _loop.StartRecording((frameTexture, frame) =>
        {
            // The stop path takes the same gate, so a surface is never freed under a draw in flight.
            lock (_recordGate)
            {
                // A pass that is armed but not yet started must not record the live source's frame: the sink is the
                // frame boundary here, so it is where "not my frame" is decided. The offline pass numbers its frames
                // from 0 with no gaps, so the sequential check also rejects the live frame that can slip in between
                // arming and the pass.
                if (offlineTimestamps && (!_offlineArmed || frame != offlineFrame))
                    return;
                if (offlineTimestamps)
                    offlineFrame++;

                Interlocked.Increment(ref _sinkCalls);

                // Offline stamps the frame index against the encoder's own rate: the file decides the timeline, not
                // the wall clock, so a render is reproducible and exactly as long as the source.
                long timestampHns = offlineTimestamps
                    ? frame * 10_000_000 / fps
                    : (long)(_time.GetElapsedTime(recordStartTimestamp).TotalSeconds * 10_000_000);

                _encoder?.Encode(frameTexture, timestampHns);

                if (!offlineTimestamps && audio is { } live)
                {
                    // Arm the Output tap on the first recorded frame, not before it: PCM mixed between the
                    // UI's StartRecording call and this frame would otherwise be prepended to the track and
                    // put the audio slightly ahead of frame 0.
                    if (!outputTapArmed)
                    {
                        _outputMixer.StartOutputTap();
                        outputTapArmed = true;
                    }

                    // The cursor advances by whole frames, so every chunk lands at the time it was captured.
                    int read;
                    while ((read = _outputMixer.ReadOutputPcm(pcmBuffer)) > 0)
                    {
                        long audioTs = audioFrames * 10_000_000L / live.SampleRate;
                        _encoder?.EncodeAudio(pcmBuffer.AsSpan(0, read), audioTs);
                        audioFrames += read / live.BlockAlign;
                    }
                }
                else if (offlineTimestamps && audio is not null && _fileAudio is { } fileAudio)
                {
                    // Drain up to half a frame past the current video frame; a later block waits for its frame, and
                    // nothing is drained past the last frame's window, so the MP4 is exactly as long as the video.
                    long limit = timestampHns + 10_000_000L / (2L * Math.Max(1, fps));
                    if (!hasPending)
                        hasPending = fileAudio.TryRead(out pending, out pendingTs);
                    while (hasPending && pendingTs <= limit)
                    {
                        _encoder?.EncodeAudio(pending.Span, pendingTs);
                        hasPending = fileAudio.TryRead(out pending, out pendingTs);
                    }
                }
            }
        }, captureWidth, captureHeight);

        return target;
    }

    /// <summary>[Query] Summary of the most recent finalized recording for the UI status bar.</summary>
    public string LastRecordingSummary => _lastRecordingSummary;

    /// <summary>[Query] Encoder actually engaged for the current/last take (codec and rate after any fallback ladder).</summary>
    public string? LastRecordingNote => _lastRecordingNote;

    /// <summary>
    /// [Command] Three-step non-blocking stop: (1) disarm RenderLoop and await frame-boundary quiescence,
    /// (2) drain worker/MFT and finalize MP4 off the UI thread, (3) release Skia/D3D12/11on12 GPU surfaces on the
    /// render thread (or via RenderLoop's shutdown drain).
    /// </summary>
    public async Task StopRecordingAsync()
    {
        IVideoEncoder? encoder = Interlocked.Exchange(ref _encoder, null);
        if (encoder is null)
            return;

        _recordingStopping = true;
        try
        {
            await _loop.DisarmRecordingAsync().ConfigureAwait(false);
            _outputMixer.StopOutputTap();

            string path = _target;
            string? pipelineStats = encoder.PipelineStats;
            string? encoderName = encoder.EncoderName;
            string? codecConfiguration = encoder.CodecConfiguration;
            await Task.Run(() =>
            {
                lock (_recordGate)
                {
                    encoder.Stop();
                }
            }).ConfigureAwait(false);

            string? failure = encoder.FinalizeFailure ?? encoder.FirstFailure;
            long written = encoder.FramesWritten;
            long dropped = encoder.FramesDropped;
            long writeFailures = encoder.WriteFailures;
            _finalWrittenFrames = written;
            _finalDroppedFrames = dropped;
            _finalWriteFailures = writeFailures;
            _finalEncoderName = encoderName;
            _finalCodecConfiguration = codecConfiguration;
            _finalPipelineStats = pipelineStats;

            Action? renderCleanup = encoder.TakeRenderCleanup();
            if (renderCleanup is not null)
                await _loop.RunGpuCleanupAsync(renderCleanup).ConfigureAwait(false);

            encoder.Dispose();

            long size = File.Exists(path) ? new FileInfo(path).Length : 0;
            _lastRecordingSummary = failure is not null
                ? $"Ошибка записи: {failure}"
                : (written == 0 || size == 0
                    ? "Запись пуста (0 кадров)"
                    : $"Сохранено ({written} к., {size / 1024} КБ{(dropped > 0 ? $", дропов {dropped}" : string.Empty)}): {path}");
        }
        finally
        {
            _recordingStopping = false;
        }
    }

    // Synchronous teardown only after RenderLoop.Dispose() has already stopped the render thread.
    private void StopRecordingAfterLoopStopped()
    {
        _outputMixer.StopOutputTap();
        IVideoEncoder? encoder = Interlocked.Exchange(ref _encoder, null);
        if (encoder is null)
            return;

        _loop.StopRecording();
        string? pipelineStats = encoder.PipelineStats;
        string? encoderName = encoder.EncoderName;
        string? codecConfiguration = encoder.CodecConfiguration;
        lock (_recordGate)
        {
            encoder.Stop();
            _finalWrittenFrames = encoder.FramesWritten;
            _finalDroppedFrames = encoder.FramesDropped;
            _finalWriteFailures = encoder.WriteFailures;
            _finalEncoderName = encoderName;
            _finalCodecConfiguration = codecConfiguration;
            _finalPipelineStats = pipelineStats;
            encoder.TakeRenderCleanup()?.Invoke();
            encoder.Dispose();
        }
    }

    /// <summary>[Command] UI thread: creates a platform monitor popup window at the target display bounds.</summary>
    public IMonitorWindow CreateMonitorWindow(int x, int y, int width, int height)
        => _rig.CreateMonitorWindow(x, y, width, height);

    /// <summary>
    /// [Command] UI thread: queues creation of the monitor swapchain on the render thread while the caller keeps
    /// the HWND alive. Returns false on degrade/failure.
    /// </summary>
    public Task<bool> AttachMonitorAsync(nint hwnd, int width, int height)
        => _disposed ? Task.FromResult(false) : _loop.AttachMonitorAsync(hwnd, width, height);

    /// <summary>
    /// [Command] UI thread: queues monitor swapchain disposal on the render thread; await before destroying HWND.
    /// </summary>
    public Task DetachMonitorAsync() => _loop.DetachMonitorAsync();

    /// <summary>
    /// [Command] UI thread: queues creation of the clean output-window swapchain on the render thread.
    /// </summary>
    public Task<bool> AttachOutputWindowAsync(nint hwnd, int width, int height)
        => _disposed ? Task.FromResult(false) : _loop.AttachOutputWindowAsync(hwnd, width, height);

    /// <summary>
    /// [Command] UI thread: queues output-window swapchain disposal on the render thread; await before closing HWND.
    /// </summary>
    public Task DetachOutputWindowAsync() => _loop.DetachOutputWindowAsync();

    /// <summary>[Command] UI thread: forwards the output window's client size to the render thread (non-blocking).</summary>
    public void ResizeOutputWindow(int width, int height) => _loop.ResizeOutputWindow(width, height);

    /// <summary>[Query] Where a recording lands when the shell does not name a file: the configured folder, else Videos.</summary>
    private string DefaultRecordingPath(string extension = ".mp4", string? directory = null)
        => Path.Combine(RecordingFolderFor(directory),
            "OpenVJ-" + _time.GetLocalNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + extension);

    /// <summary>[Query] The configured recording folder (trimmed), or the user's Videos folder when unset.</summary>
    internal static string RecordingFolderFor(string? configuredDirectory)
    {
        string configured = configuredDirectory?.Trim() ?? string.Empty;
        if (configured.Length > 0)
            return configured;
        string folder = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        return folder.Length == 0 ? Path.GetTempPath() : folder;
    }

    private readonly List<RecordingRecoveryCandidate> _pendingRecovery = [];

    /// <summary>[Query] Crashed ffmpeg takes found at startup, offered for mux in the status bar.</summary>
    public IReadOnlyList<RecordingRecoveryCandidate> PendingRecordingRecovery => _pendingRecovery;

    /// <summary>
    /// [Command] Muxes every pending crashed take into its final file (pool thread: ffmpeg can take
    /// seconds) and deletes the intermediates on success. Returns a user-facing summary.
    /// </summary>
    public string RecoverPendingRecordings()
    {
        if (_pendingRecovery.Count == 0)
            return "Нет незавершённых записей для восстановления.";

        AppSettings settings = AppSettingsStore.Load();
        string? ffmpegPath = FfmpegLocator.ResolvePath(settings.Ffmpeg.PathOverride);
        if (ffmpegPath is null)
            return "Восстановление невозможно: ffmpeg не найден.";

        FfmpegVideoOptions options = ToFfmpegOptions(settings.Ffmpeg, ffmpegPath);
        int recovered = 0;
        string? lastError = null;
        foreach (RecordingRecoveryCandidate candidate in _pendingRecovery.ToArray())
        {
            if (_rig.MuxRecoveredRecording(options, candidate.TempVideoPath, candidate.TempAudioPath, candidate.FinalPath, out string? error))
            {
                TryDeleteFile(candidate.TempVideoPath);
                if (candidate.TempAudioPath is not null)
                    TryDeleteFile(candidate.TempAudioPath);
                _pendingRecovery.Remove(candidate);
                recovered++;
            }
            else
            {
                lastError = error;
            }
        }

        return recovered > 0
            ? $"Восстановлено записей: {recovered}."
            : $"Восстановление не удалось: {lastError}";
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    internal static FfmpegVideoOptions ToFfmpegOptions(FfmpegSettings ffmpeg, string ffmpegPath)
        => new()
        {
            FfmpegPath = ffmpegPath,
            Container = NormalizeContainer(ffmpeg.Container),
            VideoCodec = ffmpeg.VideoCodec,
            QualityMode = ffmpeg.QualityMode,
            Crf = ffmpeg.Crf,
            BitrateKbps = ffmpeg.BitrateKbps,
            RateControl = ffmpeg.RateControl,
            Preset = ffmpeg.Preset,
            Profile = ffmpeg.Profile,
            PixelFormat = ffmpeg.PixelFormat,
            AudioCodec = ffmpeg.AudioCodec,
            AudioBitrateKbps = ffmpeg.AudioBitrateKbps,
            AudioSampleRate = ffmpeg.AudioSampleRate,
            AudioChannels = ffmpeg.AudioChannels,
            ExtraArgs = ffmpeg.ExtraArgs,
            FrameTiming = ffmpeg.FrameTiming,
        };

    private static string NormalizeContainer(string? container)
        => container?.Trim().TrimStart('.').ToLowerInvariant() switch
        {
            "mkv" => "mkv",
            "mov" => "mov",
            _ => "mp4",
        };

    /// <summary>
    /// [Command] Opens a video file asynchronously as the live source (spec §9.1), cancelling any earlier open in
    /// flight so a late or timed-out decoder is disposed cleanly and never overwrites a newer selection.
    /// </summary>
    public async Task OpenFileAsync(string path, bool offline = false, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        CancellationTokenSource cts;
        long generation;
        lock (_fileOpenGate)
        {
            _activeFileOpenCts?.Cancel();
            _activeFileOpenCts?.Dispose();
            cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _activeFileOpenCts = cts;
            generation = ++_fileOpenGeneration;
        }

        // Interactive imports open paused on frame 0 so the user explicitly starts playback from the timeline.
        IVideoSource source = await _capture.CreateFileSourceAsync(path, offline, startPaused: !offline, cts.Token)
            .ConfigureAwait(false);

        bool won;
        lock (_fileOpenGate)
        {
            won = !_disposed && generation == _fileOpenGeneration && !cts.IsCancellationRequested;
            if (ReferenceEquals(_activeFileOpenCts, cts))
            {
                _activeFileOpenCts = null;
                cts.Dispose();
            }
        }

        if (!won)
        {
            _capture.ReleaseFileSource(source);
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }

        if (offline)
            source.SetOffline(true);

        _loop.SetFileSource(source, SceneRenderer.FileSourceId(path));
        _fileSource = source;
        _playback = source as IMediaPlayback;
        _filePath = path;
    }

    /// <summary>[Query] Path of the file the session decodes, or null when the camera feeds the graph.</summary>
    public string? CurrentFile => _filePath;

    /// <summary>[Query] Per-stream audio catalog and host for control nodes, or null on headless platforms.</summary>
    public IAudioStreamHost? AudioStreams => _audioStreams;

    /// <summary>[Query] Copies the live analyzer band snapshot for <paramref name="streamKey"/> into <paramref name="destination"/>
    /// for the inspector spectrum curve; returns false and zeroes the buffer when the stream has no frames yet.
    /// </summary>
    public bool TryCopyAudioBands(string streamKey, float[] destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!string.IsNullOrEmpty(streamKey) && _audioRegistry.TryGetBands(streamKey, out ReadOnlySpan<float> bands))
        {
            int count = Math.Min(bands.Length, destination.Length);
            for (int i = 0; i < count; i++)
                destination[i] = float.IsFinite(bands[i]) ? Math.Clamp(bands[i], 0f, 1f) : 0f;
            if (count < destination.Length)
                Array.Clear(destination, count, destination.Length - count);
            return true;
        }

        Array.Clear(destination);
        return false;
    }

    /// <summary>[Query] Live transport state of an audio-file stream (position, duration, playing).</summary>
    public bool TryGetAudioFileState(string streamKey, out AudioFileState state)
    {
        if (_audioStreams is not null)
            return _audioStreams.TryGetAudioFileState(streamKey, out state);

        state = default;
        return false;
    }

    /// <summary>
    /// [Command] Real-time capture of the current live scene for the Render button when no video file is open
    /// (procedural/generator source, optionally with a routed audio-file track). Duration is the longest enabled
    /// audio-file track, or 10 s when the scene has no audio file; the normal live encoder settings and Output-bus
    /// audio tap apply.
    /// </summary>
    public async Task<(string Path, long Frames, long Written, long Failed, string? Error)> RenderCurrentSceneAsync(
        string? outputPath = null, Action<string>? onProgress = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_host.Width < 16 || _host.Height < 16)
            throw new InvalidOperationException("Виджет ещё не разложен: рендер можно начать после первого кадра.");
        if (IsRecording || _recordingStopping)
            throw new InvalidOperationException("Запись уже идёт: остановите её перед рендером сцены.");
        if (_loop.Paused)
            throw new InvalidOperationException("Снимите рендер с паузы перед запуском рендера сцены.");

        double duration = FindSceneAudioDurationSeconds();
        if (!(duration > 0.1d))
            duration = DefaultProceduralRenderSeconds;

        AppSettings settings = AppSettingsStore.Load();
        bool ffmpeg = string.Equals(settings.Ffmpeg.Backend, "ffmpeg", StringComparison.OrdinalIgnoreCase);
        string target = outputPath ?? DefaultRenderPath(
            null, ffmpeg ? NormalizeContainer(settings.Ffmpeg.Container) : "mp4");
        StartRecording(target);

        long startTimestamp = _time.GetTimestamp();
        long written = 0;
        long failed = 0;
        string? error = null;
        try
        {
            while (true)
            {
                IVideoEncoder? active = _encoder;
                if (active is null)
                {
                    error = "энкодер остановился";
                    break;
                }

                double elapsed = _time.GetElapsedTime(startTimestamp).TotalSeconds;
                written = active.FramesWritten;
                failed = active.WriteFailures;
                string? failure = active.FirstFailure ?? active.FinalizeFailure;
                if (failure is not null)
                {
                    error = failure;
                    break;
                }

                if (elapsed >= duration)
                    break;

                onProgress?.Invoke($"Рендер сцены: {elapsed:F1} / {duration:F1} с");
                await Task.Delay(200).ConfigureAwait(false);
            }
        }
        finally
        {
            IVideoEncoder? active = _encoder;
            written = Math.Max(written, active?.FramesWritten ?? 0);
            failed = Math.Max(failed, active?.WriteFailures ?? 0);
            string? failure = active?.FirstFailure ?? active?.FinalizeFailure;
            if (error is null && failure is not null)
                error = failure;
            await StopRecordingAsync().ConfigureAwait(false);
        }

        if (error is null && _lastRecordingSummary.StartsWith("Ошибка записи:", StringComparison.Ordinal))
            error = _lastRecordingSummary["Ошибка записи:".Length..].Trim();

        return (target, written, written, failed, error);
    }

    private const double DefaultProceduralRenderSeconds = 10d;

    private double FindSceneAudioDurationSeconds()
    {
        double longest = 0d;
        (SceneGraph? DeckA, SceneGraph? DeckB) awake = _scene.AwakeGraphs;
        CollectAudioDuration(awake.DeckA, ref longest);
        CollectAudioDuration(awake.DeckB, ref longest);
        return longest;
    }

    private void CollectAudioDuration(SceneGraph? graph, ref double longest)
    {
        if (graph is null)
            return;

        for (int i = 0; i < graph.Nodes.Count; i++)
        {
            SceneNode node = graph.Nodes[i];
            if (!node.Enabled || !string.Equals(node.EffectId, ControlNodeCatalog.AudioFileId, StringComparison.Ordinal))
                continue;

            string? path = node.AssetOf(AssetPathKey.PathParamId);
            if (string.IsNullOrWhiteSpace(path))
                continue;

            IAudioFileSource? probe = _capture.CreateFileAudioSource(AssetPathKey.Canonicalize(path));
            if (probe is null)
                continue;

            try
            {
                if (probe.DurationSeconds > longest)
                    longest = probe.DurationSeconds;
            }
            finally
            {
                probe.Dispose();
            }
        }
    }

    /// <summary>[Command] Sets master viewport speaker monitoring volume [0, 1] and Mute cleanly.</summary>
    public void SetAudioMonitor(float volume, bool muted) => _outputMixer.SetMaster(volume, muted);

    /// <summary>
    /// [Command] Headless render of the open file (spec §10.3): the same graph and the same writer as the record button,
    /// driven at a fixed 1/fps timestep so every file frame is rendered exactly once at its own rate. Nothing is
    /// presented, so the pass runs at GPU speed; progress is reported through <paramref name="onProgress"/>. Returns the
    /// output path, the frames rendered and the failure text (null when the MP4 was finalized).
    /// </summary>
    public async Task<(string Path, long Frames, long Written, long Failed, string? Error)> RenderFileAsync(
        string? outputPath = null, Action<string>? onProgress = null, string? sourcePath = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_host.Width < 16 || _host.Height < 16)
            throw new InvalidOperationException("Виджет ещё не разложен: рендер можно начать после первого кадра.");

        string path = sourcePath ?? _filePath
            ?? throw new InvalidOperationException("Сначала откройте видеофайл: рендер идёт по его дорожке.");

        // A render reads the file once from its first frame, so it gets its own reader in the deterministic pull.
        // SetCurrentPosition fails on an advanced-processing reader (measured E_INVALIDARG): a new reader is the rewind.
        IVideoSource fresh = await _capture.CreateFileSourceAsync(path, offline: true, startPaused: false, CancellationToken.None)
            .ConfigureAwait(false);
        int fps = (int)Math.Round(fresh.Info.Fps > 0 ? fresh.Info.Fps : 30);
        AppSettings renderSettings = AppSettingsStore.Load();
        bool ffmpegRender = string.Equals(renderSettings.Ffmpeg.Backend, "ffmpeg", StringComparison.OrdinalIgnoreCase);
        string target = outputPath ?? DefaultRenderPath(
            path, ffmpegRender ? NormalizeContainer(renderSettings.Ffmpeg.Container) : "mp4");

        // The pass muxes the source's own audio track; a file without one (or a rig without a decoder) is video only.
        IAudioFileSource? audioSource = _capture.CreateFileAudioSource(path);
        _fileAudio = audioSource;

        try
        {
            StartRecording(target, fps, offlineTimestamps: true);
            // Arm before starting the offline pass so frame 0 is never skipped by the sink gate.
            _offlineArmed = true;
            _loop.BeginOfflinePass(fps, fresh, SceneRenderer.FileSourceId(path));
            _fileSource = fresh;
            _playback = fresh as IMediaPlayback;
            _filePath = path;
        }
        catch
        {
            await StopRecordingAsync().ConfigureAwait(false);
            _capture.ReleaseFileSource(fresh);
            audioSource?.Dispose();
            _fileAudio = null;
            throw;
        }

        try
        {
            long renderStartTimestamp = _time.GetTimestamp();
            while (true)
            {
                (long frame, bool done, string? error) = _loop.OfflineProgress;
                if (done)
                {
                    // The active encoder reports for both paths: a hardware take used to read written=0 here
                    // because only the CPU writer was consulted.
                    long written = _encoder?.FramesWritten ?? 0;
                    long failed = _encoder?.WriteFailures ?? 0;
                    string? rejection = _encoder?.FirstFailure ?? _encoder?.FinalizeFailure;
                    return (target, frame, written, failed, error ?? rejection);
                }

                onProgress?.Invoke($"Рендер: {frame} кадров, {_time.GetElapsedTime(renderStartTimestamp).TotalSeconds:F0} с, {fresh.Describe()}");
                await Task.Delay(RenderProgressIntervalMilliseconds).ConfigureAwait(false);
            }
        }
        finally
        {
            // The MP4 index is written before the source leaves offline mode, so nothing writes into a closed writer.
            _offlineArmed = false;
            await StopRecordingAsync().ConfigureAwait(false);
            fresh.SetOffline(false);
            _loop.EndOfflinePass();
            audioSource?.Dispose();
            _fileAudio = null;
        }
    }

    /// <summary>[Query] Where a render lands when the shell does not name a file: the source's name in Videos.</summary>
    private string DefaultRenderPath(string? source, string extension = "mp4")
    {
        string folder = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (folder.Length == 0)
            folder = Path.GetTempPath();

        string name = source is null ? "OpenVJ-render" : Path.GetFileNameWithoutExtension(source) + "-render";
        return Path.Combine(folder, name + "-" + _time.GetLocalNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
            + "." + extension);
    }

    /// <summary>[Command] Stops the decoder and cancels any in-flight open; the camera (or generator) takes the viewport back.</summary>
    public void CloseFile()
    {
        lock (_fileOpenGate)
        {
            _fileOpenGeneration++;
            _activeFileOpenCts?.Cancel();
            _activeFileOpenCts?.Dispose();
            _activeFileOpenCts = null;
        }

        _loop.CloseFile();
        _fileSource = null;
        _playback = null;
        _filePath = null;
    }

    /// <summary>[Query] True when an open video file decoder is currently paused.</summary>
    public bool IsFilePaused => _playback?.IsPaused ?? false;

    /// <summary>[Command] Toggles pause/resume on the active video file decoder without freezing the GPU loop.</summary>
    public bool ToggleFilePause()
    {
        if (_playback is not { } playback)
            return false;

        bool next = !playback.IsPaused;
        playback.SetPaused(next);
        return next;
    }

    /// <summary>[Command] Seeks the active video file decoder to <paramref name="seconds"/>.</summary>
    public void SeekFile(double seconds) => _playback?.SeekSeconds(seconds);

    /// <summary>[Command] Restarts the active video file from frame zero and resumes playback.</summary>
    public void RestartFile()
    {
        if (_playback is not { } playback)
            return;

        playback.SetPaused(false);
        playback.SeekSeconds(0);
    }

    /// <summary>[Command] Hands a new scene to the render thread (a palette insertion), applied between frames.</summary>
    public void SetScene(SceneGraph graph) => _loop.RequestScene(graph);

    /// <summary>[Query] Snapshots the current show (banks, modular control graph, transport) into a <c>scene/3</c> preset.</summary>
    public OpenVJ.Core.Presets.ScenePreset ExportPreset(string id, string title, string? mappingProfile = null)
        => _scene.ExportPreset(id, title, mappingProfile);

    /// <summary>[Command] Queues a loaded <c>scene/3</c> (or migrated <c>scene/2</c>) preset for the render thread between frames.</summary>
    public void LoadPreset(OpenVJ.Core.Presets.ScenePreset preset) => _loop.RequestPreset(preset);

    /// <summary>[Command] F9: toggles the DoD stress chain (ten passes + merge + cutout).</summary>
    public void ToggleStress() => _loop.ToggleStress();

    /// <summary>
    /// Teardown order (spec §3): stop the render thread and release its plane wraps, stop the capture side (the rig
    /// stops the source and unwraps the 11On12 bridges), drop the Skia objects, then release the swapchain.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        lock (_fileOpenGate)
        {
            _fileOpenGeneration++;
            _activeFileOpenCts?.Cancel();
            _activeFileOpenCts?.Dispose();
            _activeFileOpenCts = null;
        }

        _loop.Dispose();
        if (_loop.IsRunning)
        {
            // The render thread outlived the bounded stop. Freeing the backend, bridges or swapchain under it is
            // a native use-after-free, so keep the whole GPU rig alive with the process and tear nothing else down.
            Trace.WriteLine("[viewport] render thread still alive after teardown; keeping GPU objects alive.");
            return;
        }

        StopRecordingAfterLoopStopped();
        // _loop.Dispose() already stopped the render thread and drained/disposed monitor + output-window swapchains.
        _midi?.Dispose();
        _audioMonitor?.Dispose();
        _audioStreams?.Dispose();
        _audio.Dispose();
        // Instances only reference shaders the backend owns: drop them before the backend tears its cache down.
        _scene.Dispose();
        if (_mask is not null)
            DisposeDetached(_mask.DisposeAsync(), "mask");
        // The rig stops the source, unwraps every 11on12 resource, then drops the backend and the swapchain; the
        // loop already released its plane wraps, so no Skia object points at a bridge texture when they go.
        _rig.Dispose();
    }

    // Source lifecycle runs on the pool: Media Foundation blocks and may await inside StartAsync/DisposeAsync,
    // so the UI thread must never be the one waiting on a continuation it would have to resume itself.
    private static void RunDetached(Func<Task> operation) => Task.Run(operation).GetAwaiter().GetResult();

    // Teardown must continue even when a worker refuses to stop: a failed dispose never strands the swapchain.
    private static void DisposeDetached(ValueTask teardown, string label)
    {
        try
        {
            RunDetached(() => teardown.AsTask());
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"[{label}] teardown failed: {exception.Message}");
        }
    }
}

internal readonly record struct SessionDiagnostics(
    string Capture,
    string Mask,
    string Audio,
    string Midi,
    string Quality,
    string OpenFile);
