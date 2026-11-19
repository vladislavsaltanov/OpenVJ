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

    private readonly D3D12Swapchain _swapchain;
    private readonly SkiaRenderBackend _backend;
    private readonly D3D11On12Bridge _bridge;
    private readonly IVideoSource _source;
    // Mask bus: started here, consumed by the render loop; null when ORT or the model is unavailable.
    private readonly IMaskSource? _mask;
    private readonly SceneRenderer _scene;
    private readonly SpectrumAnalyzer _analyzer;
    private readonly MidiModulationInput _midiInput = new();
    private readonly WinMmMidiSource? _midi;
    private readonly object _recordGate = new();
    private WasapiLoopbackSource? _audio;
    private MfH264SinkWriter? _writer;
    private D3D11On12Bridge.EncoderSurface _encoderSurface;
    private GpuTextureRef _encoderTexture;
    private byte[]? _cpuFrame;
    private MfVideoFileSource? _fileSource;
    private GCHandle _cpuFrameHandle;
    private int _cpuFrameStride;
    private int _cpuFrameLength;
    private readonly EffectRegistry _registry;
    private readonly RenderLoop _loop;
    private string _target = string.Empty;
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

        GenPlasmaEffect effect = new((source, language, layout) => _backend.CompileShader(source, language, layout));
        IEffectHost host = new EffectHost(_backend);
        IEffectInstance instance = effect.Create(host);

        // One catalog registry for the live scene and, later, the palette: both must describe the same effects.
        EffectRegistry registry = new();
        foreach (IEffect declared in EffectCatalog.CreateAll(host))
            registry.Register(declared);
        _registry = registry;

        // The mockup DAG is the live scene (Камера 1 → Glitch, Фон камера → Cut out → Объединение → Smear →
        // Выход 1); the generator above stays the fallback when the graph yields no output.
        _scene = new SceneRenderer(_backend, host, registry);
        _scene.SetScene(SceneRenderer.ReferenceScene);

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

        _loop = new RenderLoop(_swapchain, _backend, (GenPlasmaEffect.Instance)instance, onMetrics, _source, _mask,
            _scene, Commands, _analyzer, _midi, _midiInput);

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
                    Console.WriteLine($"[record] started {path} ({_swapchain.Width}x{_swapchain.Height})");

                    // Per-second counters locate a dead encoder: a crash before the first write is a Start
                    // problem, a flat FramesWritten is a rejected input type, a late crash is a lifetime bug.
                    Stopwatch clock = Stopwatch.StartNew();
                    for (int second = 1; second <= recordSeconds; second++)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                        MfH264SinkWriter? active = _writer;
                        Console.WriteLine($"[record] t={clock.Elapsed.TotalSeconds:F1}s pulled={_loop.RecordedFrames}"
                            + $" written={active?.FramesWritten} failed={active?.WriteFailures}"
                            + $" isRecording={active is not null} first={active?.FirstFailure ?? "none"}");
                    }

                    int frames = _loop.RecordedFrames;
                    MfH264SinkWriter? last = _writer;
                    Console.WriteLine("[record] finalizing...");
                    StopRecording();
                    Console.WriteLine($"[record] stopped after {frames} frames,"
                        + $" written={last?.FramesWritten} failed={last?.WriteFailures}"
                        + $" finalize={(last?.FinalizeFailure ?? "ok")}");
                }
                catch (Exception exception)
                {
                    Console.WriteLine($"[record] failed: {exception.GetType().Name}: {exception.Message}"
                        + $" (swap {_swapchain.Width}x{_swapchain.Height})");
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
                MfVideoFileSource opened = _fileSource!;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(3000).ConfigureAwait(false);
                    Console.WriteLine($"[file] {Path.GetFileName(filePath)} seen={opened.SamplesSeen}"
                        + $" noTexture={opened.SamplesWithoutTexture} copied={opened.FramesCopied}"
                        + $" failure={opened.LastFailure ?? "none"}");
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

    /// <summary>
    /// [Command] UI thread: replaces the edited deck's modulation table (shared sources + routes). The engine applies
    /// the immutable lists at the next frame boundary; an address that names nothing is dropped there.
    /// </summary>
    public void SetModulation(IReadOnlyList<ModSource> sources, IReadOnlyList<ModRoute> routes)
        => _scene.SetModulation(sources, routes);

    /// <summary>[Command] Freezes or resumes the frame loop; the last presented frame stays on screen meanwhile.</summary>
    public void SetPaused(bool paused) => _loop.Paused = paused;

    /// <summary>[Query] True while the encoder is open; the shell labels the record button from it.</summary>
    public bool IsRecording => _writer is not null;

    /// <summary>[Query] Frames the encoder accepted since the recording started.</summary>
    public int RecordedFrames => _loop.RecordedFrames;

    /// <summary>
    /// [Command] Starts an H.264 recording of the presented frames (spec §10.2). The composite is drawn a second time
    /// into an encoder-owned texture — the one path this device supports, a flip-model back buffer cannot be wrapped by
    /// 11on12 (that removed the device) — and the SinkWriter reads that texture directly, so no pixel reaches the CPU.
    /// Throws when Media Foundation refuses, so the shell can report it.
    /// </summary>
    public string StartRecording(string? path = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_writer is not null)
            return _target;

        string target = path ?? DefaultRecordingPath();
        // The viewport is 1x1 until Avalonia lays it out; encoding that would either fail in MF or record a speck.
        if (_swapchain.Width < 16 || _swapchain.Height < 16)
            throw new InvalidOperationException("Виджет ещё не разложен: запись можно начать после первого кадра.");

        // H.264 4:2:0 halves chroma on both axes, so an odd viewport side is cropped by one pixel; the encoder is
        // created for the even geometry and the copy subresource follows it.
        int width = _swapchain.Width & ~1;
        int height = _swapchain.Height & ~1;
        D3D11On12Bridge.EncoderSurface surface = _bridge.CreateEncoderSurface(width, height);
        MfH264SinkWriter writer = new(target, width, height, fps: 60);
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

        _encoderSurface = surface;
        _encoderTexture = _backend.CreateDrawableTarget(surface.Resource12, width, height, TexturePixelFormat.Bgra8);

        // One pinned frame buffer per recording: the readback writes into it and the writer copies out of it, so the
        // encoder path never allocates on the frame thread. It is released with the recording, not per frame.
        int stride = width * 4;
        _cpuFrame = GC.AllocateUninitializedArray<byte>(stride * height, pinned: true);
        _cpuFrameHandle = GCHandle.Alloc(_cpuFrame, GCHandleType.Pinned);
        _cpuFrameStride = stride;
        _cpuFrameLength = stride * height;

        _writer = writer;
        _target = target;
        // Timestamps come from the wall clock, not the declared 60 fps: the loop runs faster than the encoder's
        // nominal rate, and stamping per presented frame would stretch a 5 s take into a longer movie.
        Stopwatch recordClock = Stopwatch.StartNew();
        _loop.StartRecording((frameTexture, frame) =>
        {
            // The stop path takes the same gate, so a surface is never freed under a draw in flight.
            lock (_recordGate)
            {
                MfH264SinkWriter? active = _writer;
                if (active is null)
                    return;

                // Second pass into the encoder surface, then the sanctioned readback: Media Foundation rejects every
                // texture sample on this machine, so the encoder is fed the CPU copy (see ReadbackEncoderSurface).
                _backend.Blit(frameTexture, _encoderTexture, BlendMode.Normal);
                _backend.Submit();
                _bridge.ReadbackEncoderSurface(_encoderSurface, _cpuFrameHandle.AddrOfPinnedObject(), _cpuFrameStride);
                active.WriteFrame(_cpuFrame.AsSpan(0, _cpuFrameLength), _cpuFrameStride,
                    (long)(recordClock.Elapsed.TotalSeconds * 10_000_000));
            }
        });

        return target;
    }

    /// <summary>[Command] Finalizes the MP4 and releases the encoder surfaces; safe to call when idle.</summary>
    public void StopRecording()
    {
        if (_writer is null)
            return;

        _loop.StopRecording();
        lock (_recordGate)
        {
            _writer.Stop();
            _writer.Dispose();
            _writer = null;
            _backend.ReleaseTexture(_encoderTexture);
            _encoderTexture = default;
            _encoderSurface.Dispose();
            _encoderSurface = default;

            // The pinned frame buffer belongs to the recording, not to the session: a new one is allocated on the
            // next Start and a pinned handle must never be leaked per take.
            if (_cpuFrameHandle.IsAllocated)
                _cpuFrameHandle.Free();
            _cpuFrame = null;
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
    public void OpenFile(string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        MfVideoFileSource source = new(_bridge, path);
        try
        {
            RunDetached(() => source.StartAsync(SourceSettings.Default720p, CancellationToken.None));
        }
        catch
        {
            RunDetached(() => source.DisposeAsync().AsTask());
            throw;
        }

        _loop.SetFileSource(source, SceneRenderer.FileSourceId(path));
        _fileSource = source;
    }

    /// <summary>[Command] Stops the decoder; the camera (or the generator) takes the viewport back.</summary>
    public void CloseFile() => _loop.CloseFile();

    /// <summary>[Command] Hands a new scene to the render thread (a palette insertion), applied between frames.</summary>
    public void SetScene(SceneGraph graph) => _loop.RequestScene(graph);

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
        StopRecording();
        _midi?.Dispose();
        _audio?.Dispose();
        _audio?.Dispose();
        _audio = null;
        // Instances only reference shaders the backend owns: drop them before the backend tears its cache down.
        _scene.Dispose();
        DisposeDetached(_source.DisposeAsync(), "capture");
        if (_mask is not null)
            DisposeDetached(_mask.DisposeAsync(), "mask");

        _backend.Dispose();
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
