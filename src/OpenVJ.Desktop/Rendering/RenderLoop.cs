using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenVJ.Control.Commands;
using OpenVJ.Core.Capture;
using OpenVJ.Core.Inference;
using OpenVJ.Core.Scene;
using OpenVJ.Platform.Contract;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Rendering;

/// <summary>Metrics snapshot of the last reporting window. The only render data the UI thread ever reads.</summary>
/// <param name="SourceSuffix">Short source label ("SYN 720p") or empty when no capture source runs.</param>
/// <param name="MaskHertz">Mask backend throughput; null while no mask source is active.</param>
/// <param name="MaskProvider">Mask provider name ("DmlExecutionProvider"); empty while inactive.</param>
/// <param name="StressMs">Stress-chain issue time; null while the chain is off.</param>
internal readonly record struct FrameMetrics(double Fps, double MsAvg, double MsP95, long AllocBytesPerFrame,
    string SourceSuffix, double? MaskHertz, string MaskProvider, double? StressMs, double Bpm, string DeckText,
    double? AudioPeak, string DegradeLabel = "", bool HasVideo = false, bool VideoPaused = false,
    double VideoPositionSeconds = 0, double VideoDurationSeconds = 0,
    IReadOnlyDictionary<string, float>? ControlLevels = null,
    IReadOnlyDictionary<string, float>? ControlPortLevels = null,
    int MonitorIndex = 0, bool MonitorActive = false,
    double? MaskAgeMs = null, long? MaskAgeFrames = null,
    long CaptureDroppedFrames = 0, long FileDroppedFrames = 0, long MaskDroppedFrames = 0,
    double? EventToPixelMs = null,
    float OutputAudioLevel = 0f,
    float OutputAudioDb = -48f,
    long PacerMisses = 0,
    long PacerFrames = 0,
    double AcquireWaitAvgMs = 0,
    double PresentCallAvgMs = 0,
    double PacerLateP50Ms = 0,
    double PacerLateP95Ms = 0,
    double PacerLateP99Ms = 0,
    double WorkMsAvg = 0,
    double WorkMsP95 = 0,
    bool HalfResActive = false,
    bool FrameSkipActive = false,
    bool Recording = false);

/// <summary>
/// Frame loop on its own MTA thread: BeginFrame -> scene DAG (or capture CONV) -> Present -> EndFrame.
/// Pacing comes from the blocking vsync Present, so there is no timer and no sleep in the loop.
/// A capture source is optional: with one, camera frames feed the scene; without a scene picture the frame is
/// cleared to a dark background instead of drawing a generator the user did not put in the graph.
/// </summary>
internal sealed class RenderLoop : IDisposable
{
    private const long NoPendingResize = 0;
    private const int MaskSize = 256;
    private const int MaskSubmitInterval = 2;

    /// <summary>Offline mask wait bound: a stalled worker leaves the previous mask instead of hanging the pass.</summary>
    private const int MaskFrameWaitMs = 2000;
    private const int PurgeFrameInterval = 600;
    private const int OccludedWaitMs = 50;
    private const int OccludedProbeStep = 5;

    private readonly IRenderHost _host;
    private readonly IEngineRenderBackend _backend;
    private readonly TimeProvider _time;
    private readonly IFramePacer _pacer;
    private readonly IVideoSource? _source;
    private readonly IMaskSource? _mask;
    private readonly StressChain _stress;
    private readonly SceneRenderer? _scene;
    private readonly CommandQueue? _commands;
    private readonly OpenVJ.Audio.SpectrumAnalyzer? _analyzer;
    private readonly OpenVJ.Core.Midi.IMidiIn? _midi;
    private readonly OpenVJ.Control.Midi.MidiModulationInput? _midiInput;
    private readonly OpenVJ.Control.Midi.IControlRouter? _controlRouter;
    private readonly Action<OpenVJ.Core.Midi.ControlTargetKind>? _onMidiShellAction;
    private readonly Action<FrameCommand> _applyMidiCommand;
    private readonly Action<string, GpuTextureRef> _setSceneSource;

    // Render-thread scratch: one frame's queued/MIDI commands, coalesced by SceneRenderer.ApplyCommands
    // so a burst validates each touched node once instead of once per tick.
    private readonly List<FrameCommand> _commandBatch = new(64);
    private readonly List<FrameCommand> _midiCommandBatch = new(64);

    // Recorder sink: set by the shell on the UI thread, read on the render thread once per frame. A single
    // delegate is allocated when recording starts, never per frame.
    private volatile Action<GpuTextureRef, long>? _recordSink;
    private int _recordFrames;
    private volatile bool _recording;
    private volatile int _recordCaptureWidth;
    private volatile int _recordCaptureHeight;
    private volatile bool _throttlePreviewOnRecord;

    private readonly OutputSurfaceCoordinator _outputs;
    private readonly FrameMetricsTracker _metrics;
    private readonly Func<bool> _isActiveLoop;
    private readonly Func<bool> _isShuttingDown;
    private readonly Func<FrameMetricsSnapshotInput> _captureMetricsSnapshot;
    private readonly AssetSession _assets;
    private readonly AudioStreamSession _audioStreams;
    private readonly NodePreviewStore _previews = new();
    private readonly NodePreviewStore _palettePreviews = new();
    private readonly byte[] _paletteScratch = new byte[NodePreviewStore.ByteCount];
    private readonly PalettePreviewSourceProvider _paletteSourceProvider = new();
    private GraphScheduler? _paletteScheduler;
    private string _paletteEffectId = string.Empty;
    private int _paletteCooldown;
    private readonly NodePreviewPump _previewPump;
    private readonly OpenVJ.Audio.AudioOutputMixer? _outputMixer;
    private readonly FileAudioPlaybackSnapshot _filePlayback = new();
    private bool _loopExited;
    private OfflinePass? _offline;
    private bool _wasInOfflinePass;
    private bool _wasMaskActive;
    private readonly ManualResetEventSlim _stopSignal = new(false);
    private readonly Thread _thread;

    // RGB888 at the model input size: one buffer for the whole session, refilled by the downscale stage.
    private readonly byte[] _maskRgb = new byte[MaskSize * MaskSize * 3];

    // Plane wraps this loop handed to the backend; released on the render thread, before the bridge unwraps
    // its resources, so Skia never holds an image of a dead ID3D12Resource (spec §3 teardown order).
    private readonly List<GpuTextureRef> _planeWraps = new(8);

    private GpuTextureRef _frameTexture;
    private GpuTextureRef _halfFrameTexture;
    private GpuTextureRef _sourceTexture;

    // Resolved Output-node settings for the frame currently being produced (bank data, applied at the boundary).
    private int _outputWidth;
    private int _outputHeight;
    private int _outputFps;
    private long _nextFrameDue;
    private long _pacerFrames;
    private long _pacerMisses;
    private readonly double[] _pacerLatenessMs = new double[600];
    private readonly double[] _pacerLatenessScratch = new double[600];
    private int _pacerLatenessIndex;
    private int _pacerLatenessCount;
    private readonly OpenVJ.Control.Transport.AutoDegradeController _degrade;

    /// <summary>Decode target of the video file source; a separate slot so a camera frame is never overwritten.</summary>
    private GpuTextureRef _fileTexture;

    private long _pendingResize;
    private SceneGraph? _pendingScene;
    private OpenVJ.Core.Presets.ScenePreset? _pendingPreset;
    private IVideoSource? _fileSource;
    private IVideoSource? _pendingFileSource;
    private volatile bool _fileCloseRequested;
    private string _fileSourceId = string.Empty;
    private volatile bool _paused;
    private volatile bool _displaySuspended;
    private long _frameIndex;
    private long _lastRenderedFrameNumber;
    private long _loopStartTimestamp;
    private double _lastMidiSeconds;
    private bool _hasInput;
    private bool _hasAppliedMask;
    private long _lastMaskFrameIndex;
    private double _lastMaskTimestampSeconds;
    private double? _lastEventToPixelMs;

    // Temporary diagnostic buffer (OPENVJ_PROBE): 16x16 RGB readback of the source and the composite.
    private readonly byte[]? _probeRgb =
        Environment.GetEnvironmentVariable("OPENVJ_PROBE") is null ? null : new byte[16 * 16 * 4];
    private bool _sceneBroken;
    private bool _started;
    private bool _disposed;

    public RenderLoop(IRenderHost host, IEngineRenderBackend backend,
        Action<FrameMetrics> onMetrics, IVideoSource? source = null, IMaskSource? mask = null,
        SceneRenderer? scene = null, CommandQueue? commands = null,
        OpenVJ.Audio.SpectrumAnalyzer? analyzer = null, OpenVJ.Core.Midi.IMidiIn? midi = null,
        OpenVJ.Control.Midi.MidiModulationInput? midiInput = null,
        OpenVJ.Control.Midi.IControlRouter? controlRouter = null,
        Action<OpenVJ.Core.Midi.ControlTargetKind>? onMidiShellAction = null,
        Func<nint, int, int, IMonitorOutput>? createMonitorOutput = null,
        TimeProvider? timeProvider = null,
        IFramePacer? framePacer = null,
        IAssetDecoder? assetDecoder = null,
        ICaptureRig? captureRig = null,
        IAudioStreamHost? audioStreamHost = null,
        OpenVJ.Audio.AudioOutputMixer? outputMixer = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        ArgumentNullException.ThrowIfNull(onMetrics);
        _time = timeProvider ?? TimeProvider.System;
        _pacer = framePacer ?? PollFramePacer.Instance;
        _degrade = new OpenVJ.Control.Transport.AutoDegradeController(_time, budgetMs: 16.67);
        _source = source;
        _mask = mask;
        _scene = scene;
        _commands = commands;
        _analyzer = analyzer;
        _midi = midi;
        _midiInput = midiInput;
        _controlRouter = controlRouter;
        _onMidiShellAction = onMidiShellAction;
        _outputs = new OutputSurfaceCoordinator(createMonitorOutput);
        _metrics = new FrameMetricsTracker(_time, _degrade, BuildSourceSuffix(source), onMetrics);
        _isActiveLoop = () => !_disposed && _started && !Volatile.Read(ref _loopExited);
        _isShuttingDown = () => Volatile.Read(ref _loopExited) || _disposed;
        _captureMetricsSnapshot = CaptureMetricsSnapshot;
        _applyMidiCommand = CollectMidiCommand;
        _setSceneSource = scene is not null ? scene.SetSource : static (_, _) => { };
        _assets = new AssetSession(backend, assetDecoder, captureRig);
        _previewPump = new NodePreviewPump(backend, _previews);
        // Hover previews capture from inside the scheduler, right after the hovered step writes its slot —
        // after the frame that slot may already hold a later node's pixels.
        scene?.SetPreviewHook((deck, instanceId, texture) =>
        {
            if (deck == scene.EditDeck)
                _previewPump.CaptureStep(instanceId, texture);
        });
        _outputMixer = outputMixer;
        _audioStreams = new AudioStreamSession(audioStreamHost, ReadFilePlaybackState, _assets.GetVideoPlaybackState, outputMixer);

        // Pass shaders compile through the same backend cache generators use; nothing is compiled here.
        _stress = new StressChain(backend, (shader, language, layout) => backend.CompileShader(shader, language, layout), _time);

        // Thread defaults to MTA. The swapchain/backend were created on the UI thread in ViewportHost.Ready;
        // D3D12 device/queue/fence are thread-safe, and all frame work happens exclusively on this loop.
        _thread = new Thread(Run) { IsBackground = true, Name = "OpenVJ render loop" };
    }
    /// <summary>[Query] Render-thread owner for <c>gen.image</c> and <c>gen.video_loop</c> GPU assets and statuses.</summary>
    public AssetSession Assets => _assets;

    /// <summary>
    /// [Query] Node mini-preview hand-off: the UI thread sets the requested ids and reads published thumbnails
    /// from it; the render thread fills it through the pump. No GPU type crosses this seam.
    /// </summary>
    public NodePreviewStore Previews => _previews;

    /// <summary>[Query] Palette hover-preview hand-off: the browser publishes the hovered effect id, the render
    /// thread fills the slot by running that one effect over the current input frame.</summary>
    public NodePreviewStore PalettePreviews => _palettePreviews;

    /// <summary>[Query] True while a recording is open; the UI reads it to label the button.</summary>
    public bool IsRecording => _recording;

    /// <summary>[Query] Frames handed to the encoder since the recording started.</summary>
    public int RecordedFrames => Volatile.Read(ref _recordFrames);

    /// <summary>
    /// [Query] Pixel size the graph renders at, resolved from the edited bank's Output node. Present scales it to
    /// the preview; the recorder uses it as the encoder geometry. Read cross-thread; two ints may tear for one
    /// frame around a resolution change, which the record path only sees when the user starts a take.
    /// </summary>
    public (int Width, int Height) OutputSize => (_outputWidth, _outputHeight);

    /// <summary>[Query] Output frame-rate cap in Hz, or 0 when the display refresh paces the loop.</summary>
    public int OutputFps => _outputFps;

    /// <summary>[Command] Enables or disables rolling p95 auto-degradation (spec §15.2).</summary>
    public bool AutoDegradeEnabled
    {
        get => _degrade.Enabled;
        set => _degrade.Enabled = value;
    }

    public string DegradeLabel => _degrade.Label;

    /// <summary>
    /// [Query] Label for the status row: during recording auto-degrade is bypassed for the graph, so the raw
    /// controller label alone would claim a half-res render that is not actually happening.
    /// </summary>
    public string EffectiveDegradeLabel => _recording && _degrade.Level != OpenVJ.Control.Transport.DegradeLevel.Full
        ? $"{_degrade.Label} (запись: full-res)"
        : _degrade.Label;

    /// <summary>
    /// [Command] UI thread: while recording, present the preview/monitor only every 4th rendered frame
    /// (15 fps at 60) to keep Present/vsync work off the graph. The recorded file is unaffected.
    /// </summary>
    public bool ThrottlePreviewOnRecord
    {
        get => _throttlePreviewOnRecord;
        set => _throttlePreviewOnRecord = value;
    }

    /// <summary>
    /// [Command] UI thread: arms the recorder. The sink runs on the render thread after the scene has drawn into the
    /// frame texture and before it is presented, so it encodes exactly the frame that goes on screen. When
    /// <paramref name="captureWidth"/> and <paramref name="captureHeight"/> are positive the graph renders at that
    /// take size while recording (the preview scales it), so the encoder never upscales a viewport-sized frame.
    /// </summary>
    public void StartRecording(Action<GpuTextureRef, long> sink, int captureWidth = 0, int captureHeight = 0)
    {
        ArgumentNullException.ThrowIfNull(sink);

        int evenWidth = captureWidth > 1 && captureHeight > 1 ? captureWidth & ~1 : 0;
        _recordCaptureWidth = evenWidth;
        _recordCaptureHeight = evenWidth > 0 ? captureHeight & ~1 : 0;
        Volatile.Write(ref _recordFrames, 0);
        _recordSink = sink;
        _recording = true;
        _degrade.Reset(); // a take renders full-res; do not leave stale half-res state after it ends
    }

    /// <summary>[Command] UI thread: disarms the recorder immediately; call <see cref="DisarmRecordingAsync"/> to await render-thread quiescence.</summary>
    public void StopRecording()
    {
        _recordSink = null;
        _recording = false;
    }

    /// <summary>
    /// [Command] Disarms the recorder and completes once the render thread passes a frame boundary (or exits),
    /// guaranteeing no <see cref="RecordFrameIfArmed"/> callback is still in flight.
    /// </summary>
    public Task DisarmRecordingAsync()
    {
        _recordSink = null;
        _recording = false;
        if (!_started || Volatile.Read(ref _loopExited))
            return Task.CompletedTask;

        return RunGpuCleanupAsync(static () => { });
    }

    /// <summary>
    /// [Command] Schedules a GPU resource cleanup action (encoder target/surface/11on12 slots) strictly on the
    /// render thread, or drains it on shutdown so awaited callers never hang.
    /// </summary>
    public Task RunGpuCleanupAsync(Action cleanup)
        => _outputs.RunGpuCleanupAsync(cleanup, _isActiveLoop, _isShuttingDown);

    /// <summary>
    /// [Command] UI thread: requests creation of the secondary monitor swapchain on the render thread while the
    /// caller keeps the HWND alive. Completes false on degrade/failure or if the loop is stopped.
    /// </summary>
    public Task<bool> AttachMonitorAsync(nint hwnd, int width, int height)
        => _outputs.AttachMonitorAsync(hwnd, width, height, _isActiveLoop, _isShuttingDown);

    /// <summary>
    /// [Command] UI thread: requests disposal of the secondary monitor swapchain on the render thread; the caller
    /// must await this before destroying the monitor HWND (unless the render loop has already stopped).
    /// </summary>
    public Task DetachMonitorAsync() => _outputs.DetachMonitorAsync(_isActiveLoop, _isShuttingDown);

    /// <summary>
    /// [Command] UI thread: requests creation of the clean output-window swapchain on the render thread.
    /// </summary>
    public Task<bool> AttachOutputWindowAsync(nint hwnd, int width, int height)
        => _outputs.AttachOutputWindowAsync(hwnd, width, height, _isActiveLoop, _isShuttingDown);

    /// <summary>
    /// [Command] UI thread: requests disposal of the clean output-window swapchain on the render thread; await
    /// before destroying the window so GPU surfaces and GRContext flushes finish on the render thread.
    /// </summary>
    public Task DetachOutputWindowAsync() => _outputs.DetachOutputWindowAsync(_isActiveLoop, _isShuttingDown);

    /// <summary>[Command] UI thread: coalesces the latest output-window size for the next frame boundary (non-blocking).</summary>
    public void ResizeOutputWindow(int width, int height) => _outputs.ResizeOutputWindow(width, height);

    /// <summary>[Command] Render thread: forwards this frame's texture to the recorder, right before it is presented.</summary>
    private void RecordFrameIfArmed(GpuTextureRef frame, long frameIndex)
    {
        Action<GpuTextureRef, long>? sink = _recordSink;
        if (sink is null)
            return;

        Interlocked.Increment(ref _recordFrames);
        sink(frame, frameIndex);
    }
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started)
            return;

        _started = true;
        _thread.Start();
    }

    /// <summary>[Command] Queues a swapchain resize; applied on the render thread between frames.</summary>
    public void RequestResize(int width, int height)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Viewport size must be positive.");

        Interlocked.Exchange(ref _pendingResize, ((long)width << 32) | (uint)height);
    }

    /// <summary>[Command] F9: arms or disarms the DoD stress chain (UI thread writes, render thread reads).</summary>
    public void ToggleStress() => _stress.Enabled = !_stress.Enabled;

    /// <summary>
    /// [Command] Freezes the show: the loop parks before the next frame, so the last presented image stays on screen
    /// (flip-model presentation keeps it) and nothing is rendered or counted while paused.
    /// </summary>
    public bool Paused
    {
        get => _paused;
        set => _paused = value;
    }

    /// <summary>
    /// [Command] Suspends GPU frame submission and UI telemetry while the window is minimized, locked, or its display
    /// is powered off — unless a recording or offline render is active.
    /// </summary>
    public bool DisplaySuspended
    {
        get => _displaySuspended;
        set => _displaySuspended = value;
    }

    /// <summary>[Command] Hands a new scene to the render thread; the last request wins, applied between frames.</summary>
    public void RequestScene(SceneGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        Interlocked.Exchange(ref _pendingScene, graph);
    }

    /// <summary>[Command] Hands a deserialized preset to the render thread; applied between frames.</summary>
    public void RequestPreset(OpenVJ.Core.Presets.ScenePreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        Interlocked.Exchange(ref _pendingPreset, preset);
    }

    /// <summary>
    /// [Command] Swaps in a video-file source (spec §9.1) at the next frame boundary; the previous decoder is disposed
    /// off the render thread. While a file plays it owns the shared pool and the camera is not pulled.
    /// </summary>
    public void SetFileSource(IVideoSource? source, string sourceId)
    {
        _fileSourceId = source is null ? string.Empty : sourceId;
        _fileCloseRequested = source is null;
        IVideoSource? previous = Interlocked.Exchange(ref _pendingFileSource, source);
        if (previous is not null && !ReferenceEquals(previous, source))
            DisposeDetached(previous);
    }

    /// <summary>[Command] Stops decoding the current file; the scene keeps its last frame until the node goes away.</summary>
    public void CloseFile() => SetFileSource(null, string.Empty);

    /// <summary>
    /// [Command] Arms a headless render pass (spec §10.3): the loop stops presenting and drives the current file source
    /// at a fixed 1/fps timestep, exactly once per source frame, encoding through the armed recorder. Progress and the
    /// outcome are readable through <see cref="OfflineProgress"/>; the caller ends the pass with
    /// <see cref="EndOfflinePass"/> once it is done.
    /// </summary>
    public void BeginOfflinePass(double fps, IVideoSource source, string sourceId)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (fps <= 0)
            throw new ArgumentOutOfRangeException(nameof(fps), fps, "An offline pass needs a positive frame rate.");

        // The source travels with the pass: handing it over separately left a window in which the live path consumed
        // the file's first frames and the render came out short (measured: 239 of 240).
        _fileSourceId = sourceId;
        _fileCloseRequested = false;
        IVideoSource? previous = Interlocked.Exchange(ref _pendingFileSource, source);
        if (previous is not null && !ReferenceEquals(previous, source))
            DisposeDetached(previous);

        _offline = new OfflinePass(fps, _time);
    }

    /// <summary>[Command] Disarms the offline pass; the live loop resumes at the next frame.</summary>
    public void EndOfflinePass()
    {
        OfflinePass? pass = _offline;
        _offline = null;
        pass?.Finish("stopped");
    }

    /// <summary>[Query] Frame reached and outcome of the armed pass, or null entries when none is armed.</summary>
    public (long Frame, bool Done, string? Error) OfflineProgress
        => _offline is { } pass ? (pass.FrameIndex, pass.Done, pass.Error) : (0, false, null);

    /// <summary>
    /// [Command] Signals the loop and waits up to 2 s for the render thread to leave the frame. Returns false when
    /// the thread is still alive: the caller must then keep every GPU object it owns alive, because freeing one
    /// under a running render thread is a native use-after-free.
    /// </summary>
    public bool Stop()
    {
        _stopSignal.Set();
        _offline?.Finish("stopped");
        return !_started || !_thread.IsAlive || _thread.Join(2000);
    }

    /// <summary>[Query] True while the render thread is alive; teardown must not free GPU objects it can still touch.</summary>
    public bool IsRunning => _started && _thread.IsAlive;

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (Stop())
        {
            _stopSignal.Dispose();
            RunCleanupSafe(DropPaletteScheduler, "palettePreview.Dispose");
            return;
        }

        // The render thread outlived the bounded stop: dispose the signal now and a late frame dies with
        // ObjectDisposedException outside the frame try/catch. Leak the event with the process instead.
        Trace.WriteLine("[render] render thread did not stop within 2 s; keeping the stop signal alive.");
    }

    /// <summary>Small live-preview geometry for the palette: the effect runs at 320x180, the thumbnail is 128x72.</summary>
    private const int PalettePreviewWidth = 320;

    private const int PalettePreviewHeight = 180;

    /// <summary>
    /// [Command] Render thread, inside the frame after the scene drew: when a palette row is hovered, runs the
    /// hovered effect (catalog defaults, current input frame blitted down to preview size) on a dedicated
    /// one-node scheduler and publishes its thumbnail. Throttled to roughly every third frame; feedback
    /// effects warm their history ring in the preserved scheduler while the hover lasts. Best-effort: any
    /// failure just leaves the last thumbnail (invariant 8).
    /// </summary>
    private void RunPalettePreview(in FrameContext ctx, IRenderContext render)
    {
        IReadOnlyList<string> ids = _palettePreviews.RequestedIds;
        if (ids.Count == 0)
        {
            DropPaletteScheduler();
            return;
        }

        string effectId = ids[0];
        if (!string.Equals(effectId, _paletteEffectId, StringComparison.Ordinal))
        {
            DropPaletteScheduler();
            _paletteEffectId = effectId;
            _paletteCooldown = 0;
            _paletteScheduler = _scene?.TryCreateEffectPreviewScheduler(effectId);
        }

        if (_paletteScheduler is null)
            return;

        if (_paletteCooldown > 0)
        {
            _paletteCooldown--;
            return;
        }

        _paletteCooldown = 4;

        GpuTextureRef input = CurrentInputTexture;
        if (_fileSource is null && _scene is not null && !WantsLiveSource() && _frameTexture.IsValid)
            input = _frameTexture; // generator-only scene: the skipped live source texture is not initialized
        if (input.IsValid && (input.Width != PalettePreviewWidth || input.Height != PalettePreviewHeight))
        {
            GpuTextureRef small = render.RentTempTexture(PalettePreviewWidth, PalettePreviewHeight);
            if (small.IsValid)
            {
                render.Blit(input, small);
                input = small;
            }
        }

        _paletteSourceProvider.Texture = input;
        GpuTextureRef output = _paletteScheduler.Execute(in ctx, render, _paletteSourceProvider, PalettePreviewWidth, PalettePreviewHeight);
        if (output.IsValid
            && _backend.TryCaptureRgba(output, _paletteScratch, NodePreviewStore.Width, NodePreviewStore.Height))
        {
            _palettePreviews.Publish(effectId, _paletteScratch);
        }
    }

    private void RunPalettePreviewSafe(in FrameContext ctx, IRenderContext render)
    {
        try
        {
            RunPalettePreview(in ctx, render);
        }
        catch (Exception exception)
        {
            TraceCleanupFailure("palettePreview.Run", exception);
        }
    }

    /// <summary>[Command] Render thread: disposes the palette preview scheduler when the hover ends or moves.</summary>
    private void DropPaletteScheduler()
    {
        _paletteScheduler?.Dispose();
        _paletteScheduler = null;
        _paletteEffectId = string.Empty;
        _paletteCooldown = 0;
    }

    /// <summary>Feeds the palette preview scheduler the input texture the loop just blitted for this frame.</summary>
    private sealed class PalettePreviewSourceProvider : ISourceFrameProvider
    {
        public GpuTextureRef Texture;

        public bool TryGetSource(string sourceId, out GpuTextureRef texture)
        {
            texture = Texture;
            return texture.IsValid;
        }
    }

    private void Run()
    {
        try
        {
            _loopStartTimestamp = _time.GetTimestamp();
            CreateFrameTarget();
            _metrics.Initialize(LoopElapsedSeconds());

            while (!_stopSignal.IsSet)
            {
                try
                {
                    ApplyPendingResize();
                    _outputs.ProcessPending(_stopSignal.IsSet);
                    if (!WaitWhilePaused() || !WaitWhileOccludedOrSuspended())
                        break;

                    ApplyPendingResize();
                    _outputs.ProcessPending(_stopSignal.IsSet);
                    long earliestCommandTimestamp = ApplySceneAndCommands();
                    DrainMidi();
                    ApplyOutputSettings();

                    // A headless pass replaces the presented frame entirely: no vsync pacing, no Present, fixed timestep.
                    if (_offline is { } pass)
                    {
                        if (!_wasInOfflinePass)
                        {
                            _outputMixer?.SetHardwareMuted(true);
                            _audioStreams.ClearStreams();
                        }
                        _wasInOfflinePass = true;
                        StepOffline(pass);
                        continue;
                    }

                    if (_wasInOfflinePass)
                    {
                        _wasInOfflinePass = false;
                        _mask?.ResetState();
                        _outputMixer?.SetHardwareMuted(false);
                    }

                    if (_assets.IsOfflineActive)
                        _assets.ExitOfflineMode(_setSceneSource);

                    if (_scene is not null)
                    {
                        _assets.Reconcile(_scene.AwakeGraphs, _setSceneSource);
                        _audioStreams.Reconcile(_scene.AwakeGraphs, _fileSourceId, _scene.Crossfader);
                        if (_assets.HasReadyAsset)
                            _hasInput = true;
                    }

                    ApplyOutputPacing();
                    long frameStart = _time.GetTimestamp();
                    long frameNumber = _frameIndex++;
                    _lastRenderedFrameNumber = frameNumber;
                    FrameContext ctx = new(frameNumber, LoopElapsedSeconds());
                    IRenderContext render = _backend.BeginFrame();
                    VideoFrame frame = default;
                    VideoFrame fileFrame = default;
                    IVideoSource? fileSource = _fileSource;
                    bool acquired = false;
                    bool fileAcquired = false;
                    bool skipRender = false;
                    long renderEndTimestamp = frameStart;
                    try
                    {
                        // Camera and video file decode onto independent bridges so both can stay live together.
                        // Generator-only and file-only scenes skip the live source entirely: with a 1080p
                        // synthetic capture that was a CPU upload + GPU convert every frame with no consumer.
                        acquired = WantsLiveSource() && _source is not null && _source.TryAcquireLatestFrame(out frame);
                        if (acquired && frame.IsValid)
                        {
                            ConvertFrame(frame);
                            _hasInput = true;
                            PublishSceneSources();
                        }

                        // Non-blocking pull (spec §6.1): a slow renderer drops frames on the decoder side only.
                        _filePlayback.Write(_fileSourceId, fileSource);
                        fileAcquired = fileSource is not null && fileSource.TryAcquireLatestFrame(out fileFrame);
                        if (fileAcquired && fileFrame.IsValid)
                        {
                            _backend.BlitExternal(WrapPlane(fileFrame), _fileTexture);
                            _hasInput = true;
                            _scene?.SetSource(_fileSourceId, _fileTexture);
                        }

                        // History 0 is the raw input: the scene overwrites the presentation target later in this frame.
                        _backend.SetCurrentInput(fileSource is null ? _sourceTexture : _fileTexture);

                        if (_scene is not null)
                            _assets.PullVideoFrames(_setSceneSource);

                        skipRender = ShouldSkipDegradedFrame(_recording, _degrade.FrameDivisor, frameNumber, _hasInput);
                        if (!skipRender)
                        {
                            RenderScene(ctx, render);

                            // Palette hover preview: still inside the frame, an extra small one-effect pass
                            // over the current input when a palette row is hovered. Budgeted and best-effort.
                            RunPalettePreviewSafe(in ctx, render);
                        }

                        // Mask bus runs before the stress chain, and off the RAW capture: the scene already applied the
                        // cutout, so reading the composited frame back would feed the mask its own output.
                        PublishMaskFrame(frameNumber);
                        ApplyLatestMask();

                        _stress.Run(ctx, render, _frameTexture, _outputWidth, _outputHeight);

                        ProbeOnce(frameNumber);

                        // The recorder draws the presented frame a second time into its own surface: the second pass is the
                        // supported path (a flip-model back buffer cannot be wrapped by 11on12).
                        RecordFrameIfArmed(_frameTexture, frameNumber);

                        renderEndTimestamp = _time.GetTimestamp();
                        // Optional preview sacrifice while recording: the graph and encoder stay full-rate,
                        // only the window/monitor Present is throttled to every 4th frame.
                        if (ShouldPresentFrame(_recording, _throttlePreviewOnRecord, frameNumber))
                        {
                            _backend.Present(_frameTexture, OutputTargets.Preview);
                            _outputs.Present(_frameTexture);
                            if (earliestCommandTimestamp != 0)
                                _lastEventToPixelMs = Math.Max(0d, _time.GetElapsedTime(earliestCommandTimestamp).TotalMilliseconds);
                        }
                        else
                        {
                            // Flush the frame's GPU work without touching the swapchain.
                            _backend.Present(_frameTexture, OutputTargets.None);
                        }
                    }
                    finally
                    {
                        // Isolate each cleanup call so a failing EndFrame never leaks acquired source or asset frames.
                        // Direct try/catch keeps this per-frame path allocation-free (no delegate/closure per call).
                        try
                        {
                            _backend.EndFrame(render);
                        }
                        catch (Exception exception)
                        {
                            TraceCleanupFailure("EndFrame", exception);
                        }

                        if (acquired && _source is { } source)
                        {
                            try
                            {
                                source.ReleaseFrame(frame);
                            }
                            catch (Exception exception)
                            {
                                TraceCleanupFailure("source.ReleaseFrame", exception);
                            }
                        }

                        if (fileAcquired && fileSource is not null)
                        {
                            try
                            {
                                fileSource.ReleaseFrame(fileFrame);
                            }
                            catch (Exception exception)
                            {
                                TraceCleanupFailure("file.ReleaseFrame", exception);
                            }
                        }

                        try
                        {
                            _assets.ReleasePulledVideoFrames(notifyConsumed: false);
                        }
                        catch (Exception exception)
                        {
                            TraceCleanupFailure("assets.ReleasePulledVideoFrames", exception);
                        }
                    }

                    RecordFrame(frameStart, renderEndTimestamp);
                    if (frameNumber > 0 && (frameNumber % PurgeFrameInterval) == 0)
                        _backend.PurgeUnlockedResources();
                }
                catch (Exception exception)
                {
                    Trace.WriteLine($"[render] loop frame error: {exception.GetType().Name}: {exception.Message}");
                }
            }
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"[render] loop initialization failed: {exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            Volatile.Write(ref _loopExited, true);
            RunCleanupSafe(_outputs.DrainOnShutdown, "Outputs.DrainOnShutdown");
            RunCleanupSafe(_audioStreams.ClearStreams, "audioStreams.ClearStreams");
            RunCleanupSafe(_filePlayback.Clear, "filePlayback.Clear");
            RunCleanupSafe(() => _assets.DisposeGpuResources(_setSceneSource), "assets.DisposeGpuResources");
            ReleasePlaneWrapsSafe();
            ReleaseFrameTargetsSafe();

            IVideoSource? pendingFile = Interlocked.Exchange(ref _pendingFileSource, null);
            if (pendingFile is not null)
                DisposeSync(pendingFile);
            if (_fileSource is { } file)
            {
                _fileSource = null;
                DisposeSync(file);
            }
        }
    }

    /// <summary>[Query] Auto-degrade may thin the preview, but a live take must receive every full-res frame.</summary>
    internal static bool ShouldSkipDegradedFrame(bool recording, int frameDivisor, long frameNumber, bool hasInput)
        => !recording && frameDivisor > 1 && (frameNumber % frameDivisor) != 0 && hasInput;

    /// <summary>[Query] Half-res rendering is a preview-only degrade; recording always captures the full graph.</summary>
    internal static bool UseHalfResTarget(bool forceFullRes, bool recording, float resolutionScale, bool halfFrameValid)
        => !forceFullRes && !recording && resolutionScale < 1f && halfFrameValid;

    /// <summary>[Query] Preview throttle toggle: while recording, present every 4th frame only.</summary>
    internal static bool ShouldPresentFrame(bool recording, bool throttlePreview, long frameNumber)
        => !recording || !throttlePreview || (frameNumber % 4) == 0;

    /// <summary>
    /// [Query] Output FPS cap for pacing. With Output fps=Auto (0) the blocking vsync Present is the only
    /// pacer; when recording throttle skips 3 of 4 Presents, fall back to a 60 Hz grid so frames don't burst.
    /// </summary>
    internal static int EffectivePacingFps(int outputFps, bool recording, bool throttlePreview)
        => outputFps > 0 ? outputFps : recording && throttlePreview ? 60 : 0;

    /// <summary>
    /// Scene first, generator as the fallback (spec §6.1). The graph output is copied into the frame texture so the
    /// mask readback, the stress chain and Present keep reading one presentation target instead of three call
    /// sites learning about the scene. Before the first capture frame arrives the scene has nothing to show, so the
    /// generator keeps the viewport alive exactly as it did before the graph existed.
    /// </summary>
    private void RenderScene(in FrameContext ctx, IRenderContext render, bool forceFullRes = false)
    {
        if (_scene is not null && !_sceneBroken)
        {
            bool drawn;
            try
            {
                // Spec §15.2: half-res degradation renders the graph into a half-size slot and upscales via Blit.
                // Recording keeps the full-res target: an encoder cannot recover detail lost to a preview degrade.
                if (UseHalfResTarget(forceFullRes, _recording, _degrade.ResolutionScale, _halfFrameTexture.IsValid))
                {
                    drawn = _scene.Render(in ctx, render, _halfFrameTexture);
                    if (drawn)
                        render.Blit(_halfFrameTexture, _frameTexture);
                }
                else
                {
                    // The deck pair writes the composite into the presentation target itself: one awake deck is a blit,
                    // two are blended at the crossfader level (spec §12.3).
                    drawn = _scene.Render(in ctx, render, _frameTexture);
                }
            }
            catch (Exception exception)
            {
                // A device failure inside the graph is not a per-frame condition: park the scene and keep the
                // show running on the generator (degrade, never fail).
                _sceneBroken = true;
                Trace.WriteLine($"[scene] frame failed, falling back to the generator: {exception.Message}");
                drawn = false;
            }

            if (drawn)
                return;
        }

        // Nothing in the graph produced a picture (empty deck, unwired output, or a failed scene): show a dark
        // background. The shell never invents a generator the user did not place in the graph.
        render.Clear(_frameTexture);
    }

    /// <summary>
    /// Publishes the capture under every camera id: this build has one physical source, so "Камера 1" and
    /// "Фон камера" sample the same converted plane (a second device arrives with the phase-2 capture rig). Only
    /// called when a frame arrived — the engine keeps the last texture of a source that stopped producing.
    /// </summary>
    private void PublishSceneSources()
    {
        if (_scene is null)
            return;

        _scene.SetSource(SceneRenderer.CameraSourceId, _sourceTexture);
        _scene.SetSource(SceneRenderer.BackgroundCameraSourceId, _sourceTexture);
    }

    /// <summary>
    /// Frame boundary: drains the controller and advances the note pulses. A batch is bounded (a human cannot exceed
    /// 64 events per frame), and the drain loop keeps going until the ring is empty so nothing is left behind.
    /// </summary>
    private void DrainMidi()
    {
        if (_midi is null || _midiInput is null)
            return;

        double now = LoopElapsedSeconds();
        double delta = _lastMidiSeconds <= 0 ? 0 : Math.Clamp(now - _lastMidiSeconds, 0, 0.25);
        _lastMidiSeconds = now;

        Span<OpenVJ.Core.Midi.MidiMessage> batch = stackalloc OpenVJ.Core.Midi.MidiMessage[64];
        bool changed = false;
        int drained;
        while ((drained = _midi.DrainMessages(batch)) > 0)
        {
            ReadOnlySpan<OpenVJ.Core.Midi.MidiMessage> slice = batch[..drained];
            _midiInput.Apply(slice, delta);
            if (_controlRouter is not null && _scene is not null)
            {
                _controlRouter.ApplyMidiBatch(slice, _scene.Graph, _scene.Catalog, _scene.Crossfader,
                    _applyMidiCommand, _onMidiShellAction);
                // Apply the collected commands once per drained batch: coalesced edits validate each
                // touched node once, and the next drain iteration already routes against the new graph.
                if (_midiCommandBatch.Count > 0)
                {
                    bool selectedBank = HasSelectBank(_midiCommandBatch);
                    if (_scene.ApplyCommands(CollectionsMarshal.AsSpan(_midiCommandBatch)))
                    {
                        changed = true;
                        if (selectedBank)
                            _controlRouter?.ResetTakeover();
                    }

                    _midiCommandBatch.Clear();
                }
            }
        }

        if (changed)
        {
            _sceneBroken = false; // an edit or bank switch replaces whatever frame failed
            _scene?.FlushEdits();
        }
    }

    private void CollectMidiCommand(FrameCommand command) => _midiCommandBatch.Add(command);

    private static bool HasSelectBank(List<FrameCommand> batch)
    {
        for (int i = 0; i < batch.Count; i++)
        {
            if (batch[i].Kind == CommandKind.SelectBank)
                return true;
        }

        return false;
    }

    /// <summary>[Query] The texture the mask bus and history 0 sample: the decoder while a file plays, the camera otherwise.</summary>
    private GpuTextureRef CurrentInputTexture => _fileSource is null ? _sourceTexture : _fileTexture;

    /// <summary>[Query] True while an awake graph references a camera source, a mask consumer or the stress chain needs the live source.</summary>
    private bool WantsLiveSource()
        => _scene is null || _scene.RequiresLiveCamera || _scene.RequiresPersonMask || _stress.Enabled;

    /// <summary>[Command] Retires a swapped-out decoder off the render thread; MF blocks while it joins its thread.</summary>
    private static void DisposeDetached(IVideoSource source)
        => _ = Task.Run(async () => await source.DisposeAsync().ConfigureAwait(false));

    /// <summary>
    /// Frame boundary: promotes a requested file source. A decoder that failed to start never reaches this seam (the
    /// caller does not hand it over), so the swap is a pointer move.
    /// </summary>
    private static void DisposeSync(IVideoSource source)
    {
        try
        {
            source.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"[decode] teardown failed: {exception.Message}");
        }
    }

    private void ApplyPendingFileSource()
    {
        IVideoSource? requested = Interlocked.Exchange(ref _pendingFileSource, null);
        if (requested is null)
        {
            if (_fileCloseRequested)
            {
                _fileCloseRequested = false;
                IVideoSource? closed = _fileSource;
                _fileSource = null;
                _fileSourceId = string.Empty;
                if (closed is not null)
                {
                    _mask?.ResetState();
                    DisposeDetached(closed);
                }
                _filePlayback.Clear();
            }
            return;
        }

        _fileCloseRequested = false;
        IVideoSource? replaced = _fileSource;
        _fileSource = requested;
        _filePlayback.Write(_fileSourceId, requested);
        if (!ReferenceEquals(replaced, requested))
            _mask?.ResetState();
        if (replaced is not null && !ReferenceEquals(replaced, requested))
            DisposeDetached(replaced);
    }

    /// <summary>Frame pass: the hardware-converted RGBA plane is blitted into the source texture.</summary>
    private void ConvertFrame(in VideoFrame frame)
        => _backend.BlitExternal(WrapPlane(frame), _sourceTexture);

    private double LoopElapsedSeconds() => _time.GetElapsedTime(_loopStartTimestamp).TotalSeconds;

    private double LoopElapsedMilliseconds() => _time.GetElapsedTime(_loopStartTimestamp).TotalMilliseconds;

    /// <summary>
    /// Spec §6.1 downscale stage: every <see cref="MaskSubmitInterval"/> frames the frame is read back at
    /// 256x256 and handed to the mask service, so the mask rate stays below the render rate. Both the RGB
    /// buffer and the readback surface are reused; nothing is allocated in steady state. Returns true when this
    /// frame was actually submitted.
    /// </summary>
    private bool PublishMaskFrame(long frameNumber, bool offline = false)
    {
        if (_scene is not null && !_scene.RequiresPersonMask && !_stress.Enabled)
        {
            _wasMaskActive = false;
            return false;
        }

        if (_mask is null || !_mask.Enabled || !_hasInput)
        {
            if (_mask is not { Enabled: true })
                _wasMaskActive = false;
            return false;
        }

        if (!_wasMaskActive)
        {
            _wasMaskActive = true;
            if (!offline)
                _mask.ResetState();
        }

        int interval = offline ? 1 : Math.Max(MaskSubmitInterval, _degrade.MaskInterval);
        if (frameNumber % interval != 0)
            return false;

        GpuTextureRef input = CurrentInputTexture;
        try
        {
            _backend.CaptureRgb256(input, _maskRgb, MaskSize);
        }
        catch (Exception exception)
        {
            // A readback the device refuses is not a per-frame condition: park the bus, keep rendering.
            Trace.WriteLine($"[mask] capture failed, mask bus disabled: {exception.Message}");
            _mask.Enabled = false;
            _wasMaskActive = false;
            return false;
        }

        // Same monotonic TimeProvider domain used by MaskAgeMs computation on UploadMask/Report.
        return _mask.TrySubmit(_maskRgb, MaskSize, frameNumber, LoopElapsedSeconds(), input.Width, input.Height);
    }

    /// <summary>
    /// Offline (spec §10.3): the pass is headless and paced, so it waits for the mask inferred from this exact
    /// frame instead of consuming a lagged one — the result no longer depends on worker timing. Frames between
    /// submissions reuse the last mask, deterministically. A worker that dies or stalls leaves the previous mask
    /// after a bounded wait: the render degrades, never hangs.
    /// </summary>
    private void AwaitMaskFrame(long frameNumber)
    {
        if (!PublishMaskFrame(frameNumber, offline: true))
            return;

        double deadline = LoopElapsedMilliseconds() + MaskFrameWaitMs;
        while (!_stopSignal.IsSet && LoopElapsedMilliseconds() < deadline)
        {
            if (!_mask!.TryAcquireLatestMask(out PersonMask mask))
            {
                _pacer.SleepMilliseconds(1); // the worker is one inference behind by design
                continue;
            }

            if (mask.FrameIndex < frameNumber)
                continue; // a stale mask from before this submit: keep waiting for ours

            UploadMask(mask);
            return;
        }

        Trace.WriteLine($"[mask] offline frame {frameNumber}: no mask within {MaskFrameWaitMs} ms, keeping the previous one");
    }

    /// <summary>
    /// Publishes the newest mask on the bus into the R8 mask texture. A malformed mask is ignored, and a device
    /// failure parks the bus instead of killing the frame loop: the frame keeps the previous mask.
    /// </summary>
    private void ApplyLatestMask()
    {
        if (_mask is null)
            return;
        if (!_mask.TryAcquireLatestMask(out PersonMask mask) || mask.Width <= 0 || mask.Height <= 0)
            return;

        UploadMask(mask);
    }

    private void UploadMask(in PersonMask mask)
    {
        int required = checked(mask.Width * mask.Height);
        if (mask.R8 is not { Length: > 0 } r8 || r8.Length < required)
            return;

        try
        {
            _backend.UploadMask(r8, mask.Width, mask.Height);
            _hasAppliedMask = true;
            _lastMaskFrameIndex = mask.FrameIndex;
            _lastMaskTimestampSeconds = mask.TimestampSeconds;
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"[mask] upload failed, mask bus disabled: {exception.Message}");
            _mask!.Enabled = false;
        }
    }

    /// <summary>
    /// [Command] Wraps the native ID3D12Resource* behind one captured frame into the backend slot universe. The
    /// pointer lives on the engine-side frame, never on the plugin-facing <see cref="GpuTextureRef"/>; repeated
    /// frames of the same pool entry hit the backend's wrap cache, and each distinct wrap is released on teardown.
    /// </summary>
    private GpuTextureRef WrapPlane(in VideoFrame frame)
    {
        GpuTextureRef plane = frame.Texture;
        GpuTextureRef wrapped = _backend.CreateExternalTexture(frame.NativeHandle, plane.Width, plane.Height, plane.Format);
        for (int i = 0; i < _planeWraps.Count; i++)
        {
            if (_planeWraps[i].SlotId == wrapped.SlotId)
                return wrapped;
        }

        _planeWraps.Add(wrapped);
        return wrapped;
    }

    // The HUD suffix is built once from the negotiated SourceInfo and travels on the metrics snapshot, so the
    // UI thread never touches the capture source (spec §5: UI stays off the render path).
    private static string BuildSourceSuffix(IVideoSource? source)
    {
        if (source is null)
            return string.Empty;

        SourceInfo info = source.Info;
        return info.Label.Length == 0 ? $"{info.Height}p" : $"{info.Label} {info.Height}p";
    }

    /// <summary>
    /// Temporary diagnostic (OPENVJ_PROBE=1): mean RGB of the capture and of the composited frame, so a black
    /// viewport can be attributed to a missing source or to a transparent composite instead of being guessed.
    /// </summary>
    private void ProbeOnce(long frameNumber)
    {
        if (_probeRgb is null || frameNumber % 30 != 0)
            return;

        Report("src", CurrentInputTexture);
        Report("out", _frameTexture);
        return;

        void Report(string label, GpuTextureRef texture)
        {
            if (!texture.IsValid)
            {
                Console.WriteLine($"[probe] {label} invalid");
                return;
            }

            _backend.DebugCaptureRgba(texture, _probeRgb, 16);
            long r = 0, g = 0, b = 0, a = 0;
            byte minR = 255, maxR = 0;
            for (int i = 0; i < _probeRgb.Length; i += 4)
            {
                r += _probeRgb[i];
                g += _probeRgb[i + 1];
                b += _probeRgb[i + 2];
                a += _probeRgb[i + 3];
                if (_probeRgb[i] < minR) minR = _probeRgb[i];
                if (_probeRgb[i] > maxR) maxR = _probeRgb[i];
            }

            int pixels = _probeRgb.Length / 4;
            int mid = (8 * 16 + 8) * 4;
            Console.WriteLine($"[probe] {label} ({texture.Width}x{texture.Height}) mean=({r / pixels},{g / pixels},{b / pixels},{a / pixels}) R=[{minR}..{maxR}] p0=({_probeRgb[0]},{_probeRgb[1]},{_probeRgb[2]}) pMid=({_probeRgb[mid]},{_probeRgb[mid + 1]},{_probeRgb[mid + 2]})");
        }
    }

    private (int Width, int Height) ResolveOutputSize()
    {
        if (_recording)
        {
            int captureWidth = _recordCaptureWidth;
            int captureHeight = _recordCaptureHeight;
            if (captureWidth > 1 && captureHeight > 1)
                return (captureWidth, captureHeight);
        }

        return CurrentOutputSettings.Resolve(_host.Width, _host.Height);
    }

    private void CreateFrameTarget()
    {
        // Every target shares the graph geometry: the scene reads a source and writes into _frameTexture, so a frame
        // without a new capture can never feed the previous composite back in as the camera; the file decoder gets its
        // own slot so a camera frame and a file frame can never overwrite each other. All four are created at the
        // resolved output size because pass shaders sample srcTex in destination pixels: a viewport-sized source under
        // an output-sized target renders a corner picture with clamped edge smear. Present scales the frame later.
        (int outputWidth, int outputHeight) = ResolveOutputSize();
        _outputWidth = outputWidth;
        _outputHeight = outputHeight;
        _frameTexture = _backend.CreateTexture(outputWidth, outputHeight, TexturePixelFormat.Rgba8);
        _halfFrameTexture = _backend.CreateTexture(Math.Max(16, outputWidth / 2), Math.Max(16, outputHeight / 2), TexturePixelFormat.Rgba8);
        _sourceTexture = _backend.CreateTexture(outputWidth, outputHeight, TexturePixelFormat.Rgba8);
        _fileTexture = _backend.CreateTexture(outputWidth, outputHeight, TexturePixelFormat.Rgba8);
    }

    /// <summary>
    /// [Command] Re-creates every frame/source target at the resolved output size, preserving the last capture and
    /// file pixels and re-binding the scene to the new source slots. Called on a viewport resize and whenever the
    /// Output node's resolution changes: both move the graph geometry.
    /// </summary>
    private void RebuildTargets()
    {
        GpuTextureRef oldSource = _sourceTexture;
        GpuTextureRef oldFile = _fileTexture;
        bool hadInput = _hasInput;
        bool hadFile = _fileSource is not null && !string.IsNullOrEmpty(_fileSourceId);

        _backend.ReleaseTexture(_frameTexture);
        _frameTexture = default;
        _backend.ReleaseTexture(_halfFrameTexture);
        _halfFrameTexture = default;
        _sourceTexture = default;
        _fileTexture = default;
        // Ring frames hold the old geometry: a feedback node must never sample a stale-size texture.
        _backend.ResetHistory();
        _mask?.ResetState();

        try
        {
            CreateFrameTarget();

            // Preserve live source/file pixels across the change and re-bind _scene before the next frame executes.
            if (oldSource.IsValid)
            {
                _backend.Clear(_sourceTexture);
                _backend.Blit(oldSource, _sourceTexture, BlendMode.Normal);
            }

            if (oldFile.IsValid)
            {
                _backend.Clear(_fileTexture);
                if (oldFile.Width >= 16 && oldFile.Height >= 16)
                    _backend.Blit(oldFile, _fileTexture, BlendMode.Normal);
            }
        }
        finally
        {
            if (oldSource.IsValid)
                RunCleanupSafe(() => _backend.ReleaseTexture(oldSource), "RebuildTargets.oldSource");
            if (oldFile.IsValid)
                RunCleanupSafe(() => _backend.ReleaseTexture(oldFile), "RebuildTargets.oldFile");
        }

        // Re-blit paused video frames cleanly at the new aspect ratio instead of holding a startup 1x1 or stretched frame.
        if (_fileSource is IMediaPlayback { IsPaused: true } pausedFile)
            pausedFile.SeekSeconds(pausedFile.PositionSeconds);

        _hasInput = hadInput;
        if (hadInput)
        {
            PublishSceneSources();
            if (hadFile)
                _scene?.SetSource(_fileSourceId, _fileTexture);
        }
    }

    /// <summary>[Query] The edited bank's Output settings (resolution and FPS live on its Output node).</summary>
    private OutputSettings CurrentOutputSettings => _scene?.OutputSettings ?? OutputSettings.Default;

    /// <summary>
    /// [Command] Frame boundary: applies the edited bank's Output-node settings — the render size and the FPS cap.
    /// A resolution change re-creates every target (the source geometry follows the graph) and drops the history ring.
    /// </summary>
    private void ApplyOutputSettings()
    {
        OutputSettings settings = CurrentOutputSettings;

        int fps = settings.FpsOrZero;
        if (fps != _outputFps)
        {
            _outputFps = fps;
            _nextFrameDue = 0;
            // The degrade budget follows the pacing period (60 fps default when vsync-paced):
            // a fixed 16.67 ms falsely degrades healthy 30 fps frames and is lax at 144 fps.
            _degrade.SetBudgetMs(fps > 0 ? 1000.0 / fps : 16.67);
        }

        (int width, int height) = ResolveOutputSize();
        if (width == _outputWidth && height == _outputHeight && _frameTexture.IsValid)
            return;

        RebuildTargets();
    }

    /// <summary>
    /// [Command] Caps the loop to the bank's output frame rate by waiting out the rest of the frame slot. A value of
    /// 0 leaves pacing to the vsync Present. The wait goes through the stop signal, so teardown is never delayed.
    /// </summary>
    private void ApplyOutputPacing()
    {
        int pacingFps = EffectivePacingFps(_outputFps, _recording, _throttlePreviewOnRecord);
        if (pacingFps <= 0)
            return;

        long period = Math.Max(1, _time.TimestampFrequency / pacingFps);
        long now = _time.GetTimestamp();
        if (_nextFrameDue == 0 || now - _nextFrameDue > period * 4)
            _nextFrameDue = now;

        // Slot accounting: a frame that starts more than a tenth of a period late already missed its slot.
        _pacerFrames++;
        long latenessTicks = Math.Max(0, now - _nextFrameDue);
        if (latenessTicks > period / 10)
            _pacerMisses++;
        _pacerLatenessMs[_pacerLatenessIndex] = latenessTicks / (double)_time.TimestampFrequency * 1000.0;
        _pacerLatenessIndex = (_pacerLatenessIndex + 1) % _pacerLatenessMs.Length;
        _pacerLatenessCount = Math.Min(_pacerLatenessCount + 1, _pacerLatenessMs.Length);

        _pacer.WaitUntil(_stopSignal, _nextFrameDue, _time);

        _nextFrameDue += period;
    }

    private void ApplyPendingResize()
    {
        long packed = Interlocked.Exchange(ref _pendingResize, NoPendingResize);
        ApplyPendingResizeCore(packed);
    }

    /// <summary>
    /// Frame boundary, part one: parks the loop while the transport is paused. The wait is on the stop signal, so a
    /// pause never delays teardown and never spins a core.
    /// </summary>
    private bool WaitWhilePaused()
    {
        if (!_paused)
            return !_stopSignal.IsSet;

        _outputMixer?.SetHardwareMuted(true);
        try
        {
            while (_paused && !_stopSignal.IsSet)
            {
                _outputs.ProcessPendingIfAny(_stopSignal.IsSet);
                _pacer.WaitForStop(_stopSignal, 15);
            }
        }
        finally
        {
            if (!_paused && !_wasInOfflinePass)
                _outputMixer?.SetHardwareMuted(false);
        }

        return !_stopSignal.IsSet;
    }

    /// <summary>[Query] True when the frame loop should park GPU work (display off/minimized/locked/occluded unless recording/offline).</summary>
    internal static bool ShouldSuspendFrame(bool displaySuspended, bool isOccluded, bool isRecording, bool hasOfflinePass)
        => !isRecording && !hasOfflinePass && (displaySuspended || isOccluded);

    /// <summary>
    /// Parks GPU frame work and UI telemetry while occluded, minimized, locked, or with display off so DXGI/driver
    /// queues cannot churn or leak native adapter resources overnight; active recording/offline render bypasses this.
    /// </summary>
    private bool WaitWhileOccludedOrSuspended()
    {
        bool purged = false;
        int probeTick = 0;

        while (!_stopSignal.IsSet && ShouldSuspendFrame(_displaySuspended, _host.IsOccluded, _recording, _offline is not null))
        {
            if (!purged)
            {
                _backend.PurgeUnlockedResources();
                purged = true;
            }

            _outputs.ProcessPendingIfAny(_stopSignal.IsSet);

            _pacer.WaitForStop(_stopSignal, OccludedWaitMs);
            if (_stopSignal.IsSet)
                break;

            if (Interlocked.Read(ref _pendingResize) != NoPendingResize)
            {
                ApplyPendingResize();
                _host.CheckOccluded();
                continue;
            }

            if (!_displaySuspended && _host.IsOccluded && (++probeTick % OccludedProbeStep) == 0)
                _host.CheckOccluded();
        }

        return !_stopSignal.IsSet;
    }

    /// <summary>
    /// Frame boundary, part two: a requested scene replaces the graph, then the control queue is drained and the
    /// batched edits are applied once. Both happen before BeginFrame, so a frame never renders a half-applied plan.
    /// </summary>
    private long ApplySceneAndCommands()
    {
        ApplyPendingFileSource();

        OpenVJ.Core.Presets.ScenePreset? preset = Interlocked.Exchange(ref _pendingPreset, null);
        if (preset is not null)
        {
            _sceneBroken = false; // a new scene gets a fresh attempt: one bad frame must not poison the session
            _scene?.LoadPreset(preset);
        }

        SceneGraph? requested = Interlocked.Exchange(ref _pendingScene, null);
        if (requested is not null)
        {
            _sceneBroken = false;
            _scene?.SetScene(requested);
        }

        if (_commands is null || _scene is null)
            return 0;

        Span<FrameCommand> buffer = stackalloc FrameCommand[64];
        bool changed = false;
        long earliestTimestamp = 0;
        int drained;
        while ((drained = _commands.Drain(buffer)) > 0)
        {
            for (int i = 0; i < drained; i++)
            {
                long ts = buffer[i].EnqueuedTimestamp;
                if (ts != 0 && (earliestTimestamp == 0 || ts < earliestTimestamp))
                    earliestTimestamp = ts;

                _commandBatch.Add(buffer[i]);
            }
        }

        // One coalesced apply for the whole frame: a drag burst validates each touched node once.
        if (_commandBatch.Count > 0)
        {
            bool selectedBank = HasSelectBank(_commandBatch);
            if (_scene.ApplyCommands(CollectionsMarshal.AsSpan(_commandBatch)))
            {
                changed = true;
                if (selectedBank)
                    _controlRouter?.ResetTakeover();
            }

            _commandBatch.Clear();
        }

        if (changed)
            _scene.FlushEdits();
        return earliestTimestamp;
    }

    private void ApplyPendingResizeCore(long packed)
    {
        if (packed == NoPendingResize)
            return;

        int width = (int)(packed >> 32);
        int height = (int)(packed & 0xFFFF_FFFF);
        if (width == _host.Width && height == _host.Height)
            return;

        _backend.InvalidateBackBuffers(); // wraps pin the current back-buffer COM objects; ResizeBuffers fails while alive
        _host.Resize(width, height);
        RebuildTargets();
    }

    private void RecordFrame(long frameStart, long renderEnd)
    {
        bool hasFastTelemetry = _fileSource is not null
            || (_scene is not null && _scene.HasControlNodes)
            || _outputMixer is { OutputMeterLevel: > 0.005f };
        _metrics.RecordFrame(frameStart, renderEnd, LoopElapsedSeconds(), hasFastTelemetry, _captureMetricsSnapshot, _recording);
    }

    private void PacerLatenessPercentiles(out double p50, out double p95, out double p99)
    {
        int count = _pacerLatenessCount;
        if (count == 0)
        {
            p50 = 0;
            p95 = 0;
            p99 = 0;
            return;
        }

        Array.Copy(_pacerLatenessMs, _pacerLatenessScratch, count);
        Array.Sort(_pacerLatenessScratch, 0, count);
        p50 = PercentileFromSorted(_pacerLatenessScratch, count, 50);
        p95 = PercentileFromSorted(_pacerLatenessScratch, count, 95);
        p99 = PercentileFromSorted(_pacerLatenessScratch, count, 99);
    }

    private static double PercentileFromSorted(double[] sorted, int count, double percentile)
    {
        int index = Math.Min(count - 1, Math.Max(0, (int)Math.Ceiling(percentile / 100.0 * count) - 1));
        return sorted[index];
    }

    private FrameMetricsSnapshotInput CaptureMetricsSnapshot()
    {
        PacerLatenessPercentiles(out double pacerP50, out double pacerP95, out double pacerP99);
        double? maskAgeMs = _hasAppliedMask && _mask is { Enabled: true }
            ? Math.Max(0d, (LoopElapsedSeconds() - _lastMaskTimestampSeconds) * 1000.0)
            : null;
        long? maskAgeFrames = _hasAppliedMask && _mask is { Enabled: true }
            ? Math.Max(0L, _lastRenderedFrameNumber - _lastMaskFrameIndex)
            : null;
        IMediaPlayback? video = _fileSource as IMediaPlayback;

        return new FrameMetricsSnapshotInput(
            _scene,
            MaskHertz(),
            MaskProvider(),
            _stress.Enabled ? _stress.MsAverage : null,
            _scene?.Transport.Bpm ?? 0d,
            DeckText(),
            _analyzer is null ? null : _analyzer.Peak,
            video is not null,
            video?.IsPaused ?? false,
            video?.PositionSeconds ?? 0d,
            video?.DurationSeconds ?? 0d,
            CurrentOutputSettings.MonitorIndex,
            _outputs.IsMonitorAvailable,
            maskAgeMs,
            maskAgeFrames,
            _source?.DroppedFrames ?? 0,
            _fileSource?.DroppedFrames ?? 0,
            _mask?.DroppedFrames ?? 0,
            _lastEventToPixelMs,
            _outputMixer?.OutputMeterLevel ?? 0f,
            _outputMixer?.OutputDb ?? OpenVJ.Audio.AudioOutputMixer.MinMeterDb,
            _pacerMisses,
            _pacerFrames,
            _backend.SwapchainAcquireWaitAvgMs,
            _backend.SwapchainPresentAvgMs,
            pacerP50,
            pacerP95,
            pacerP99,
            EffectiveDegradeLabel,
            HalfResActive: !_recording && _degrade.ResolutionScale < 1f && _halfFrameTexture.IsValid,
            FrameSkipActive: !_recording && _degrade.FrameDivisor > 1 && _hasInput,
            Recording: _recording);
    }

    /// <summary>[Query] Which deck is on air for the HUD: "A", "B" or "A+B" while the fader is in between.</summary>
    private string DeckText()
    {
        if (_scene is null)
            return string.Empty;

        float fader = _scene.Crossfader;
        if (fader <= 0f)
            return "A";
        if (fader >= 1f)
            return "B";
        return "A+B";
    }

    // Provider label and throughput come from the mask service; both are fixed once StartAsync selected one.
    // Idle scenes (no person-mask consumer and no stress chain) report no active mask.
    private double? MaskHertz()
    {
        if (_mask is null || (_scene is not null && !_scene.RequiresPersonMask && !_stress.Enabled))
            return null;

        MaskBackendInfo info = _mask.Backend;
        return info.Provider is { Length: > 0 } ? info.Hertz : null;
    }

    private string MaskProvider()
    {
        if (_mask is null || (_scene is not null && !_scene.RequiresPersonMask && !_stress.Enabled))
            return string.Empty;

        MaskBackendInfo info = _mask.Backend;
        return info.Provider is { Length: > 0 } provider ? provider : string.Empty;
    }

    /// <summary>
    /// One iteration of a headless render (spec §10.3): pull exactly one source frame, run the same graph with a
    /// synthetic timeline, hand the result to the recorder and warm the feedback ring. Nothing is presented, so the
    /// pass runs at GPU speed instead of the display refresh, and every file frame is rendered once — the source's
    /// offline handshake guarantees the next sample is decoded only after this frame was released.
    /// </summary>
    private void StepOffline(OfflinePass pass)
    {
        if (!pass.AssetsPrepared)
        {
            pass.AssetsPrepared = true;
            if (_scene is not null)
            {
                _assets.PrepareOfflineOnRenderThread(_scene.AwakeGraphs, _setSceneSource);
                if (_assets.HasReadyAsset)
                    _hasInput = true;
            }
        }

        if (!pass.MaskResetDone)
        {
            pass.MaskResetDone = true;
            _mask?.ResetState();
        }

        // The pass is armed before the source is handed over, so it waits for the handoff instead of failing: a live
        // frame consumed in that window would shorten the render by exactly one frame.
        IVideoSource? source = _fileSource;
        for (int spin = 0; source is null && spin < OfflineFrameSpins && !_stopSignal.IsSet; spin++)
        {
            _pacer.SleepMilliseconds(1);
            source = _fileSource;
        }

        if (_stopSignal.IsSet)
        {
            pass.Finish("stopped");
            return;
        }

        if (source is null)
        {
            pass.Finish("файл не открыт");
            return;
        }

        VideoFrame offlineFrame = default;
        bool acquired = source.TryAcquireLatestFrame(out offlineFrame);
        for (int spin = 0; !acquired && spin < OfflineFrameSpins && !_stopSignal.IsSet; spin++)
        {
            if (source.OfflineCompleted)
            {
                pass.Finish();
                return;
            }

            _pacer.SleepMilliseconds(1); // the decoder is one frame behind by design
            acquired = source.TryAcquireLatestFrame(out offlineFrame);
        }

        if (_stopSignal.IsSet)
        {
            if (acquired)
                source.ReleaseFrame(offlineFrame);
            pass.Finish("stopped");
            return;
        }

        if (!acquired || !offlineFrame.IsValid)
        {
            pass.Finish(source.OfflineCompleted ? null : "декодер не отдал кадр");
            return;
        }

        long frameNumber = pass.FrameIndex;
        _lastRenderedFrameNumber = frameNumber;

        // Fixed timestep (spec §10.3): the pass sleeps only the remainder of the frame's slot. Writing ahead of the
        // timeline makes the sink writer drop samples (measured: 172 of 240 kept when unpaced, 239 of 239 paced), so the
        // clock here is the render's own timeline, not the file's.
        double due = (frameNumber + 1) / pass.Fps;
        FrameContext ctx = new(frameNumber, frameNumber / pass.Fps);
        IRenderContext? render = null;
        try
        {
            render = _backend.BeginFrame();
            _backend.BlitExternal(WrapPlane(offlineFrame), _fileTexture);
            _scene?.SetSource(_fileSourceId, _fileTexture);
            _backend.SetCurrentInput(_fileTexture);
            _hasInput = true;
            if (_scene is not null)
                _assets.PullOfflineVideoFrames(_setSceneSource, _stopSignal);

            // Spec §10.3: infer and apply THIS frame's mask before the scene runs, so the offline result is
            // frame-exact instead of a race with the inference worker.
            AwaitMaskFrame(frameNumber);
            RenderScene(ctx, render, forceFullRes: true);

            RecordFrameIfArmed(_frameTexture, frameNumber);
            pass.Advance();
        }
        finally
        {
            if (render is not null)
            {
                try
                {
                    _backend.EndFrame(render);
                }
                catch (Exception exception)
                {
                    TraceCleanupFailure("StepOffline.EndFrame", exception);
                }
            }

            try
            {
                source.ReleaseFrame(offlineFrame);
            }
            catch (Exception exception)
            {
                TraceCleanupFailure("StepOffline.ReleaseFrame", exception);
            }

            try
            {
                source.NotifyFrameConsumed();
            }
            catch (Exception exception)
            {
                TraceCleanupFailure("StepOffline.NotifyFrameConsumed", exception);
            }

            try
            {
                _assets.ReleasePulledVideoFrames(notifyConsumed: true);
            }
            catch (Exception exception)
            {
                TraceCleanupFailure("StepOffline.ReleasePulledVideoFrames", exception);
            }
        }

        double remainingMs = (due - pass.ElapsedSeconds) * 1000;
        if (remainingMs >= 1)
            _pacer.SleepMilliseconds((int)remainingMs);
    }

    private void ReleasePlaneWrapsSafe()
    {
        for (int i = 0; i < _planeWraps.Count; i++)
        {
            GpuTextureRef wrap = _planeWraps[i];
            RunCleanupSafe(() => _backend.ReleaseExternalTexture(wrap), "ReleaseExternalTexture");
        }
        _planeWraps.Clear();
    }

    private void ReleaseFrameTargetsSafe()
    {
        ReleaseTargetSlot(ref _frameTexture, "frameTexture");
        ReleaseTargetSlot(ref _halfFrameTexture, "halfFrameTexture");
        ReleaseTargetSlot(ref _sourceTexture, "sourceTexture");
        ReleaseTargetSlot(ref _fileTexture, "fileTexture");
    }

    private void ReleaseTargetSlot(ref GpuTextureRef slot, string label)
    {
        GpuTextureRef owned = slot;
        slot = default;
        if (!owned.IsValid)
            return;

        RunCleanupSafe(() => _backend.ReleaseTexture(owned), label);
    }

    private static void TraceCleanupFailure(string label, Exception exception)
        => Trace.WriteLine($"[render] {label} cleanup failed: {exception.GetType().Name}: {exception.Message}");

    private static void RunCleanupSafe(Action cleanup, string label)
    {
        try
        {
            cleanup();
        }
        catch (Exception exception)
        {
            TraceCleanupFailure(label, exception);
        }
    }

    /// <summary>State of one headless render pass: fixed timestep, frame-exact, never presented.</summary>
    private sealed class OfflinePass(double fps, TimeProvider time)
    {
        private readonly long _startTimestamp = time.GetTimestamp();

        /// <summary>[Query] Seconds since the pass was armed; the pass owns the timeline the encoder is stamped with.</summary>
        public double ElapsedSeconds => time.GetElapsedTime(_startTimestamp).TotalSeconds;

        public double Fps { get; } = fps;

        public long FrameIndex { get; private set; }

        public bool AssetsPrepared { get; set; }

        public bool MaskResetDone { get; set; }

        public bool Done { get; private set; }

        public string? Error { get; private set; }

        public void Advance() => FrameIndex++;

        public void Finish(string? error = null)
        {
            Done = true;
            Error = error;
        }
    }

    // A wedged decoder must not park the render thread: the bound is far above a normal one-frame handshake.
    private const int OfflineFrameSpins = 20_000;

    private AudioPlaybackState ReadFilePlaybackState(string streamKey)
    {
        if (Volatile.Read(ref _offline) is not null)
            return new AudioPlaybackState(0, IsPaused: true, HasVideo: false);

        return _filePlayback.Read(streamKey, _paused);
    }

    private sealed class FileAudioPlaybackSnapshot
    {
        private readonly object _gate = new();
        private string _streamKey = string.Empty;
        private double _positionSeconds;
        private bool _isPaused = true;
        private bool _hasVideo;
        private float _speed = 1f;

        public void Write(string fileSourceId, IVideoSource? source)
        {
            string key = string.Empty;
            if (!string.IsNullOrEmpty(fileSourceId))
            {
                string rawPath = fileSourceId.StartsWith(SceneRenderer.FileSourcePrefix, StringComparison.Ordinal)
                    ? fileSourceId[SceneRenderer.FileSourcePrefix.Length..]
                    : fileSourceId;
                key = AudioStreamKey.ForVideoFile(rawPath);
            }

            if (source is IMediaPlayback playback)
            {
                lock (_gate)
                {
                    _streamKey = key;
                    _positionSeconds = playback.PositionSeconds;
                    _isPaused = playback.IsPaused;
                    _hasVideo = true;
                    _speed = 1f;
                }
                return;
            }

            lock (_gate)
            {
                _streamKey = key;
                _positionSeconds = 0;
                _isPaused = true;
                _hasVideo = false;
                _speed = 1f;
            }
        }

        public void Clear() => Write(string.Empty, null);

        public AudioPlaybackState Read(string requestedStreamKey, bool transportPaused)
        {
            lock (_gate)
            {
                if (!_hasVideo || !string.Equals(_streamKey, requestedStreamKey, StringComparison.Ordinal))
                    return new AudioPlaybackState(0, IsPaused: true, HasVideo: false);

                return new AudioPlaybackState(_positionSeconds, transportPaused || _isPaused, HasVideo: true, _speed);
            }
        }
    }
}
