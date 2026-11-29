using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using OpenVJ.Control.Banks;
using OpenVJ.Control.Commands;
using OpenVJ.Control.Midi;
using OpenVJ.Control.Transport;
using OpenVJ.Core.Capture;
using OpenVJ.Core.Inference;
using OpenVJ.Core.Modulation;
using OpenVJ.Core.Scene;
using OpenVJ.Effects;
using OpenVJ.Inference;
using OpenVJ.Audio;
using OpenVJ.Platform.Win.Capture;
using OpenVJ.Platform.Win.Decode;
using OpenVJ.Platform.Win.Encode;
using OpenVJ.Platform.Win.Audio;
using OpenVJ.Platform.Win.Midi;
using OpenVJ.Plugin.Contract;
using Vortice.Direct3D11;

namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// Owns the GPU object graph for one native viewport (swapchain -> backend -> capture rig -> render loop) and
/// tears it down in reverse order. Lives outside MainWindow.axaml.cs so the UI file never names a backend type.
/// </summary>
internal sealed class ViewportSession : IDisposable
{
    private const string MaskModelPath = "models/segmentation_standin.onnx";
    private const int RenderProgressIntervalMilliseconds = 250;

    private readonly D3D12Swapchain _swapchain;
    private readonly SkiaRenderBackend _backend;
    private readonly D3D11On12Bridge _bridge;
    private readonly IVideoSource _source;
    // Mask bus: started here, consumed by the render loop; null when ORT or the model is unavailable.
    private readonly IMaskSource? _mask;
    private readonly SceneRenderer _scene;
    private readonly SpectrumAnalyzer _analyzer;
    private readonly MidiModulationInput _midiInput = new();
    private readonly ControlRouter _controlRouter = new();
    private readonly WinMmMidiSource? _midi;
    private readonly object _recordGate = new();
    private WasapiLoopbackSource? _audio;
    private MfH264SinkWriter? _writer;
    private H264HardwareEncoder? _hardwareEncoder;
    private D3D11On12Bridge.EncoderSurface _encoderSurface;
    private GpuTextureRef _encoderTexture;
    private byte[]? _cpuFrame;
    private readonly Dictionary<(int Width, int Height), D3D11On12Bridge> _fileBridges = new();
    private MfVideoFileSource? _fileSource;
    private string? _filePath;
    private GCHandle _cpuFrameHandle;
    private int _cpuFrameStride;
    private int _cpuFrameLength;
    private long _sinkCalls;
    private volatile bool _offlineArmed;
    private readonly EffectRegistry _registry;
    private readonly RenderLoop _loop;
    private string _target = string.Empty;
    private string _lastRecordingSummary = string.Empty;
    private bool _disposed;

    public ViewportSession(nint childHwnd, int width, int height, Action<FrameMetrics> onMetrics)
    {
        ArgumentNullException.ThrowIfNull(onMetrics);

        _swapchain = new D3D12Swapchain(childHwnd, width, height);
        _backend = new SkiaRenderBackend(_swapchain);

        // One device universe (spec §1): Media Foundation writes the NV12 pool through the 11On12 bridge over
        // the same D3D12 adapter/device/queue Skia renders with, so a captured frame never crosses the CPU.
        _bridge = new D3D11On12Bridge(_swapchain.AdapterPointer, _swapchain.DevicePointer, _swapchain.QueuePointer);
        _source = StartSource(_bridge);
        _mask = StartMaskSource();

        IEffectHost host = new EffectHost(_backend);

        // One catalog registry for the live scene and, later, the palette: both must describe the same effects.
        EffectRegistry registry = new();
        foreach (IEffect declared in EffectCatalog.CreateAll(host))
            registry.Register(declared);
        _registry = registry;

        // Startup chain: Camera 1 -> fx.dither -> Output; a graph with no picture shows a dark background.
        _scene = new SceneRenderer(_backend, host, registry);
        _scene.SetScene(SceneRenderer.DefaultScene);

        // Audio reactivity (spec §13): one loopback analyzer feeds every band route. A machine without a render
        // endpoint keeps the analyzer silent, which reads as "no modulation" — the show is unaffected.
        _analyzer = new SpectrumAnalyzer();
        IModulationInput audioInput = new AudioModulationInput(_analyzer);

        // MIDI in (spec §12.5): WinMM carries Note/CC/PC byte-identically to MIDI 2.0 for this model. A machine
        // without a controller, or a driver that refuses to open, leaves the MIDI sources silent.
        WinMmMidiSource? midi = null;
        if (Environment.GetEnvironmentVariable("OPENVJ_NO_MIDI") is null)
        {
            try
            {
                midi = new WinMmMidiSource();
                midi.Start();
            }
            catch (Exception exception)
            {
                Trace.WriteLine($"[midi] no controller, MIDI sources stay silent: {exception.Message}");
                midi?.Dispose();
                midi = null;
            }
        }

        _midi = midi;
        _scene.SetModulationInput(midi is null ? audioInput : new CompositeModulationInput(audioInput, _midiInput));
        _audio = new WasapiLoopbackSource(_analyzer);
        try
        {
            _audio.Start();
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"[audio] loopback unavailable, band modulation stays silent: {exception.Message}");
            _audio.Dispose();
            _audio = null;
        }

        _loop = new RenderLoop(_swapchain, _backend, onMetrics, _source, _mask,
            _scene, Commands, _analyzer, _midi, _midiInput, _controlRouter,
            kind => MidiShellAction?.Invoke(kind));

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
                    for (int attempt = 0; attempt < 60 && _swapchain.Width < 16; attempt++)
                        await Task.Delay(50).ConfigureAwait(false);

                    string path = StartRecording();
                    (int recordWidth, int recordHeight) = _loop.OutputSize;
                    string? hardwareCodec = _hardwareEncoder?.CodecConfiguration;
                    Console.WriteLine($"[record] started {path} ({recordWidth}x{recordHeight})"
                        + $" via {_hardwareEncoder?.EncoderName ?? "CPU readback"}"
                        + $" codec={(hardwareCodec ?? "n/a")}");

                    // Per-second counters locate a dead encoder: a crash before the first write is a Start
                    // problem, a flat FramesWritten is a rejected input type, a late crash is a lifetime bug.
                    Stopwatch clock = Stopwatch.StartNew();
                    for (int second = 1; second <= recordSeconds; second++)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                        MfH264SinkWriter? active = _writer;
                        H264HardwareEncoder? hardware = _hardwareEncoder;
                        Console.WriteLine($"[record] t={clock.Elapsed.TotalSeconds:F1}s pulled={_loop.RecordedFrames}"
                            + $" written={(active?.FramesWritten ?? hardware?.FramesWritten)}"
                            + $" failed={(active?.WriteFailures ?? hardware?.WriteFailures)}"
                            + $" isRecording={IsRecording}"
                            + $" first={(active?.FirstFailure ?? hardware?.FirstFailure ?? "none")}");
                    }

                    int frames = _loop.RecordedFrames;
                    long failed = _writer?.WriteFailures ?? _hardwareEncoder?.WriteFailures ?? 0;
                    string? finalize = _writer?.FinalizeFailure ?? _hardwareEncoder?.FinalizeFailure;
                    long written = _writer?.FramesWritten ?? _hardwareEncoder?.FramesWritten ?? 0;
                    Console.WriteLine("[record] finalizing...");
                    StopRecording();
                    Console.WriteLine($"[record] stopped after {frames} frames,"
                        + $" written={written} failed={failed}"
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
                    for (int attempt = 0; attempt < 60 && _swapchain.Width < 16; attempt++)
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
            try
            {
                OpenFile(filePath);
                _loop.RequestScene(SceneRenderer.CreateFileScene(filePath));

                // Harness: the decoder reports only through Trace, so its counters are printed once the file had time
                // to decode. copied=0 with noTexture>0 means the reader is not delivering D3D11 buffers.
                IVideoSource opened = _fileSource!;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(3000).ConfigureAwait(false);
                    Console.WriteLine($"[file] {Path.GetFileName(filePath)} {opened.Describe()}");
                });
            }
            catch (Exception exception)
            {
                // Harness: a silent Trace is useless in an automated run, so the reason is printed.
                Console.WriteLine($"[file] import failed, keeping the camera: {exception.GetType().Name}: {exception.Message}");
            }
        }
    }

    public void RequestResize(int width, int height) => _loop.RequestResize(width, height);

    /// <summary>
    /// [Command] Producer end of the control queue: the UI thread and, later, the MIDI callback post here, and the
    /// render loop drains at the frame boundary (spec §2.3.5).
    /// </summary>
    public CommandQueue Commands { get; } = new();

    /// <summary>[Query] Declarations the session registered; the palette lists exactly what the engine can run.</summary>
    public IReadOnlyList<IEffect> Effects => _registry.All;

    /// <summary>[Query] The clock every tempo-dependent consumer reads; the UI mirrors BPM and beat state from it.</summary>
    public ITransportClock Transport => _scene.Transport;

    /// <summary>[Query] Bank grid in slot order, so a pad index is a bank index.</summary>
    public IReadOnlyList<SceneBank> Banks => _scene.Banks;

    /// <summary>[Query] Deck the shell edits and the canvas draws.</summary>
    public Deck EditDeck => _scene.EditDeck;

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

    /// <summary>[Query] True while either encoder is open; the shell labels the record button from it.</summary>
    public bool IsRecording => _writer is not null || _hardwareEncoder is not null;

    /// <summary>[Query] Frames the encoder accepted since the recording started.</summary>
    public int RecordedFrames => _loop.RecordedFrames;

    /// <summary>[Command] Enables or disables rolling p95 auto-degradation (spec §15.2).</summary>
    public bool AutoDegradeEnabled
    {
        get => _loop.AutoDegradeEnabled;
        set => _loop.AutoDegradeEnabled = value;
    }

    /// <summary>[Query] Non-blocking snapshot of subsystem status for the Settings panel.</summary>
    public SessionDiagnostics GetDiagnostics()
    {
        SourceInfo src = _source.Info;
        string capture = $"{src.Label} {src.Width}x{src.Height} @ {src.Fps:0} fps";
        string mask = _mask is null
            ? "Недоступна (stand-in не загружен)"
            : $"{_mask.Backend.Provider} · {_mask.Backend.Hertz:0} Hz";
        string audio = _audio is null ? "Недоступен (нет loopback)" : "WASAPI loopback активен";
        string midi = _midi is null ? "Не подключен" : $"WinMM открыт ({_controlRouter.Bindings.Count} привязок)";
        string quality = _loop.DegradeLabel.Length == 0 ? "Полное качество" : _loop.DegradeLabel;
        string file = _filePath is null ? "Нет" : Path.GetFileName(_filePath);
        return new SessionDiagnostics(capture, mask, audio, midi, quality, file);
    }

    /// <summary>
    /// [Command] Starts an H.264 recording of the presented frames (spec §10.2). The composite is drawn a second time
    /// into an encoder-owned texture — a flip-model back buffer cannot be wrapped by 11on12 (that removed the device).
    /// The zero-copy path hands that texture to a hardware H.264 MFT through a keyed-mutex shared surface; when this
    /// machine has no usable hardware encoder the pinned-readback writer records instead (invariant 2 degrade).
    /// Throws when the CPU fallback refuses to start, so the shell can report it.
    /// </summary>
    public string StartRecording(string? path = null, int fps = 0, bool offlineTimestamps = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_writer is not null || _hardwareEncoder is not null)
            return _target;

        string target = path ?? DefaultRecordingPath();
        // The viewport is 1x1 until Avalonia lays it out; encoding that would either fail in MF or record a speck.
        if (_swapchain.Width < 16 || _swapchain.Height < 16)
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
        D3D11On12Bridge.EncoderSurface surface = _bridge.CreateEncoderSurface(width, height);

        // Prefer the zero-copy hardware MFT; the pinned-readback writer is the documented fallback.
        H264HardwareEncoder? hardware = H264HardwareEncoder.TryCreate(
            _swapchain.AdapterPointer, _bridge.Device11Pointer, target, width, height, nominalFps, 12_000_000,
            out string? reason);
        if (hardware is null)
            Trace.WriteLine($"[record] zero-copy hardware encode unavailable, recording via CPU readback: {reason}");

        MfH264SinkWriter? writer = null;
        if (hardware is null)
        {
            writer = new MfH264SinkWriter(target, width, height, nominalFps);
            try
            {
                writer.Start();
            }
            catch
            {
                surface.Dispose();
                writer.Dispose();
                throw;
            }
        }

        _encoderSurface = surface;
        _encoderTexture = _backend.CreateDrawableTarget(surface.Resource12, width, height, TexturePixelFormat.Bgra8);

        if (writer is not null)
        {
            // One pinned frame buffer per recording: the readback writes into it and the writer copies out of it, so the
            // CPU fallback never allocates on the frame thread. It is released with the recording, not per frame.
            int stride = width * 4;
            _cpuFrame = GC.AllocateUninitializedArray<byte>(stride * height, pinned: true);
            _cpuFrameHandle = GCHandle.Alloc(_cpuFrame, GCHandleType.Pinned);
            _cpuFrameStride = stride;
            _cpuFrameLength = stride * height;
        }

        _writer = writer;
        _hardwareEncoder = hardware;
        _target = target;
        // Timestamps come from the wall clock, not the declared 60 fps: the loop runs faster than the encoder's
        // nominal rate, and stamping per presented frame would stretch a 5 s take into a longer movie.
        Stopwatch recordClock = Stopwatch.StartNew();
        _loop.StartRecording((frameTexture, frame) =>
        {
            // The stop path takes the same gate, so a surface is never freed under a draw in flight.
            lock (_recordGate)
            {
                // A pass that is armed but not yet started must not record the live source's frame: the sink is the
                // frame boundary here, so it is where "not my frame" is decided.
                if (offlineTimestamps && !_offlineArmed)
                    return;

                Interlocked.Increment(ref _sinkCalls);

                // Offline stamps the frame index against the encoder's own rate: the file decides the timeline, not
                // the wall clock, so a render is reproducible and exactly as long as the source.
                long timestampHns = offlineTimestamps
                    ? frame * 10_000_000 / fps
                    : (long)(recordClock.Elapsed.TotalSeconds * 10_000_000);

                // Second pass into the encoder surface: the hardware MFT reads it through a shared texture, the
                // fallback reads it back to the pinned buffer.
                _backend.Blit(frameTexture, _encoderTexture, BlendMode.Normal);
                _backend.Submit();

                if (_hardwareEncoder is { } hardwareEncoder)
                {
                    if (!hardwareEncoder.TryAcquireTarget(out int slot, out ID3D11Texture2D sharedTarget))
                        return; // the encoder is behind; newest wins
                    try
                    {
                        _bridge.CopyEncoderSurfaceToShared(_encoderSurface, sharedTarget);
                    }
                    catch (Exception failure)
                    {
                        hardwareEncoder.AbortTarget(slot);
                        Trace.WriteLine($"[record] shared encoder copy failed: {failure.Message}");
                        return;
                    }
                    hardwareEncoder.Submit(slot, timestampHns);
                    return;
                }

                MfH264SinkWriter? active = _writer;
                if (active is null)
                    return;
                _bridge.ReadbackEncoderSurface(_encoderSurface, _cpuFrameHandle.AddrOfPinnedObject(), _cpuFrameStride);
                active.WriteFrame(_cpuFrame.AsSpan(0, _cpuFrameLength), _cpuFrameStride, timestampHns);
            }
        });

        return target;
    }

    /// <summary>[Query] Summary of the most recent finalized recording for the UI status bar.</summary>
    public string LastRecordingSummary => _lastRecordingSummary;

    /// <summary>[Command] Finalizes the MP4 and releases the encoder surfaces; safe to call when idle.</summary>
    public void StopRecording()
    {
        if (_writer is null && _hardwareEncoder is null)
            return;

        _loop.StopRecording();
        lock (_recordGate)
        {
            string path = _target;
            long written = 0;
            string? failure = null;

            if (_hardwareEncoder is { } hardware)
            {
                written = hardware.FramesWritten;
                try
                {
                    hardware.Stop();
                    failure = hardware.FinalizeFailure ?? hardware.FirstFailure;
                }
                catch (Exception stopFailure)
                {
                    failure = $"{stopFailure.GetType().Name}: {stopFailure.Message}";
                    Trace.WriteLine($"[record] hardware stop failed: {failure}");
                }
                written = Math.Max(written, hardware.FramesWritten);
                hardware.Dispose();
                _hardwareEncoder = null;
            }
            else if (_writer is { } writer)
            {
                written = writer.FramesWritten;
                failure = writer.FinalizeFailure ?? writer.FirstFailure;
                writer.Stop();
                failure ??= writer.FinalizeFailure ?? writer.FirstFailure;
                written = Math.Max(written, writer.FramesWritten);
                writer.Dispose();
                _writer = null;
            }

            _backend.ReleaseTexture(_encoderTexture);
            _encoderTexture = default;
            _encoderSurface.Dispose();
            _encoderSurface = default;

            // The pinned frame buffer belongs to the recording, not to the session: a new one is allocated on the
            // next Start and a pinned handle must never be leaked per take.
            if (_cpuFrameHandle.IsAllocated)
                _cpuFrameHandle.Free();
            _cpuFrame = null;

            long size = File.Exists(path) ? new FileInfo(path).Length : 0;
            _lastRecordingSummary = failure is not null
                ? $"Ошибка записи: {failure}"
                : (written == 0 || size == 0
                    ? "Запись пуста (0 кадров)"
                    : $"Сохранено ({written} к., {size / 1024} КБ): {path}");
        }
    }

    /// <summary>[Query] Where a recording lands when the shell does not name a file: the user's Videos folder.</summary>
    private static string DefaultRecordingPath()
    {
        string folder = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (folder.Length == 0)
            folder = Path.GetTempPath();

        return Path.Combine(folder,
            "OpenVJ-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".mp4");
    }

    /// <summary>
    /// [Command] Opens a video file as the live source (spec §9.1) and throws when it cannot be decoded, so the shell
    /// can report it instead of showing a black frame. The decoder borrows this session's pool and bridge.
    /// </summary>
    /// <param name="offline">True for a headless render: the source is put into the deterministic pull before the loop
    /// can consume a frame, so the render covers the file from its first frame instead of losing a race.</param>
    public void OpenFile(string path, bool offline = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        D3D11On12Bridge decodeBridge = offline
            ? _bridge
            : GetOrCreateFileBridge(path);

        // Interactive imports open paused on frame 0 so the user explicitly starts playback from the timeline.
        MfVideoFileSource source = new(decodeBridge, path, offline: offline, startPaused: !offline);
        try
        {
            RunDetached(() => source.StartAsync(SourceSettings.Default720p, CancellationToken.None));
        }
        catch
        {
            RunDetached(() => source.DisposeAsync().AsTask());
            throw;
        }

        if (offline)
            source.SetOffline(true);

        _loop.SetFileSource(source, SceneRenderer.FileSourceId(path));
        _fileSource = source;
        _filePath = path;
    }

    /// <summary>[Query] Path of the file the session decodes, or null when the camera feeds the graph.</summary>
    public string? CurrentFile => _filePath;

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
        if (_swapchain.Width < 16 || _swapchain.Height < 16)
            throw new InvalidOperationException("Виджет ещё не разложен: рендер можно начать после первого кадра.");

        string path = sourcePath ?? _filePath
            ?? throw new InvalidOperationException("Сначала откройте видеофайл: рендер идёт по его дорожке.");

        // A render reads the file once from its first frame, so it gets its own reader in the deterministic pull.
        // SetCurrentPosition fails on an advanced-processing reader (measured E_INVALIDARG): a new reader is the rewind.
        MfVideoFileSource fresh = new(_bridge, path, offline: true);
        try
        {
            RunDetached(() => fresh.StartAsync(SourceSettings.Default720p, CancellationToken.None));
        }
        catch
        {
            RunDetached(() => fresh.DisposeAsync().AsTask());
            throw;
        }
        int fps = (int)Math.Round(fresh.Info.Fps > 0 ? fresh.Info.Fps : 30);
        string target = outputPath ?? DefaultRenderPath(path);

        StartRecording(target, fps, offlineTimestamps: true);
        try
        {
            // Arm before starting the offline pass so frame 0 is never skipped by the sink gate.
            _offlineArmed = true;
            _loop.BeginOfflinePass(fps, fresh, SceneRenderer.FileSourceId(path));
            _fileSource = fresh;
            _filePath = path;
        }
        catch
        {
            StopRecording();
            RunDetached(() => fresh.DisposeAsync().AsTask());
            throw;
        }

        try
        {
            Stopwatch watch = Stopwatch.StartNew();
            while (true)
            {
                (long frame, bool done, string? error) = _loop.OfflineProgress;
                if (done)
                {
                    long written = _writer?.FramesWritten ?? 0;
                    long failed = _writer?.WriteFailures ?? 0;
                    string? rejection = _writer?.FirstFailure ?? _writer?.FinalizeFailure;
                    return (target, frame, written, failed, error ?? rejection);
                }

                onProgress?.Invoke($"Рендер: {frame} кадров, {watch.Elapsed.TotalSeconds:F0} с, {fresh.Describe()}");
                await Task.Delay(RenderProgressIntervalMilliseconds).ConfigureAwait(false);
            }
        }
        finally
        {
            // The MP4 index is written before the source leaves offline mode, so nothing writes into a closed writer.
            _offlineArmed = false;
            StopRecording();
            fresh.SetOffline(false);
            _loop.EndOfflinePass();
        }
    }

    /// <summary>[Query] Where a render lands when the shell does not name a file: the source's name in Videos.</summary>
    private static string DefaultRenderPath(string? source)
    {
        string folder = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (folder.Length == 0)
            folder = Path.GetTempPath();

        string name = source is null ? "OpenVJ-render" : Path.GetFileNameWithoutExtension(source) + "-render";
        return Path.Combine(folder, name + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".mp4");
    }

    private D3D11On12Bridge GetOrCreateFileBridge(string path)
    {
        int width = SourceSettings.Default720p.Width;
        int height = SourceSettings.Default720p.Height;
        if (MfVideoFileSource.TryProbeFrameSize(path, out int nativeW, out int nativeH))
        {
            width = nativeW;
            height = nativeH;
        }

        if (_fileBridges.TryGetValue((width, height), out D3D11On12Bridge? existing))
            return existing;

        D3D11On12Bridge created = new(_swapchain.AdapterPointer, _swapchain.DevicePointer, _swapchain.QueuePointer, width, height);
        _fileBridges.Add((width, height), created);
        return created;
    }

    /// <summary>[Command] Stops the decoder; the camera (or the generator) takes the viewport back.</summary>
    public void CloseFile()
    {
        _loop.CloseFile();
        _fileSource = null;
        _filePath = null;
    }

    /// <summary>[Query] True when an open video file decoder is currently paused.</summary>
    public bool IsFilePaused => _fileSource?.IsPaused ?? false;

    /// <summary>[Command] Toggles pause/resume on the active video file decoder without freezing the GPU loop.</summary>
    public bool ToggleFilePause()
    {
        if (_fileSource is not { } file)
            return false;

        bool next = !file.IsPaused;
        file.SetPaused(next);
        return next;
    }

    /// <summary>[Command] Seeks the active video file decoder to <paramref name="seconds"/>.</summary>
    public void SeekFile(double seconds) => _fileSource?.SeekSeconds(seconds);

    /// <summary>[Command] Restarts the active video file from frame zero and resumes playback.</summary>
    public void RestartFile()
    {
        if (_fileSource is not { } file)
            return;

        file.SetPaused(false);
        file.SeekSeconds(0);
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
    /// Teardown order (spec §3): stop the render thread and release its plane wraps, stop the capture side,
    /// drop the Skia objects, unwrap the 11On12 resources, then release the swapchain.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _loop.Dispose();
        if (_loop.IsRunning)
        {
            // The render thread outlived the bounded stop. Freeing the backend, bridges or swapchain under it is
            // a native use-after-free, so keep the whole GPU rig alive with the process and tear nothing else down.
            Trace.WriteLine("[viewport] render thread still alive after teardown; keeping GPU objects alive.");
            return;
        }

        StopRecording();
        _midi?.Dispose();
        _audio?.Dispose();
        _audio = null;
        // Instances only reference shaders the backend owns: drop them before the backend tears its cache down.
        _scene.Dispose();
        DisposeDetached(_source.DisposeAsync(), "capture");
        if (_mask is not null)
            DisposeDetached(_mask.DisposeAsync(), "mask");

        _backend.Dispose();
        foreach (D3D11On12Bridge fileBridge in _fileBridges.Values)
            fileBridge.Dispose();
        _fileBridges.Clear();
        _bridge.Dispose();
        _swapchain.Dispose();
    }

    /// <summary>
    /// [Command] Opens the camera path and degrades to the synthetic NV12 pattern when no device exists
    /// (spec §4). Both sources write the identical pool, so the render path is blind to which one won.
    /// </summary>
    private static IVideoSource StartSource(D3D11On12Bridge bridge)
    {
        MfCameraSource camera = new(bridge);
        try
        {
            RunDetached(() => camera.StartAsync(SourceSettings.Default720p, CancellationToken.None));
            return camera;
        }
        catch (NoCameraException)
        {
            Trace.WriteLine("[capture] no camera device; using the synthetic NV12 source.");
            RunDetached(() => camera.DisposeAsync().AsTask());
        }

        SyntheticNv12Source synthetic = new(bridge);
        RunDetached(() => synthetic.StartAsync(SourceSettings.Default720p, CancellationToken.None));
        return synthetic;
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

    /// <summary>
    /// [Command] Opens the mask bus (spec §3): ORT resolves its EP, loads the stand-in model and starts an MTA
    /// worker. Any failure degrades to no mask source — the viewport keeps rendering with the white stand-in.
    /// </summary>
    private static IMaskSource? StartMaskSource()
    {
        string modelPath = Path.Combine(AppContext.BaseDirectory, MaskModelPath);
        OrtMaskSource? source = null;
        try
        {
            source = new OrtMaskSource(modelPath);
            RunDetached(() => source.StartAsync(CancellationToken.None));
            return source;
        }
        catch (Exception exception)
        {
            // ponytail: ORT failures surface as a family (DllNotFound, BadImageFormat, session init), so the
            // tolerant path catches the base type: degrade-never-fail (invariant 8) beats a dead viewport.
            Trace.WriteLine($"[mask] unavailable from {modelPath}: {exception.Message}");
            if (source is not null)
                DisposeDetached(source.DisposeAsync(), "mask");
            return null;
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
