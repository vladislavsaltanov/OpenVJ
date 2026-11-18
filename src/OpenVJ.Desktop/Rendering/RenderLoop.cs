using System.Diagnostics;
using OpenVJ.Core.Capture;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Rendering;

/// <summary>Metrics snapshot of the last reporting window. The only render data the UI thread ever reads.</summary>
/// <param name="SourceSuffix">Short source label ("SYN 720p") or empty when no capture source runs.</param>
internal readonly record struct FrameMetrics(double Fps, double MsAvg, double MsP95, long AllocBytesPerFrame,
    string SourceSuffix);

/// <summary>
/// Frame loop on its own MTA thread: BeginFrame -> effect.Process (or capture CONV) -> Present -> EndFrame.
/// Pacing comes from the blocking vsync Present, so there is no timer and no sleep in the loop.
/// A capture source is optional: with one, camera frames replace the generator; without one, plasma stays
/// (degrade-never-fail, spec §5).
/// </summary>
internal sealed class RenderLoop : IDisposable
{
    private const int RingSize = 120;
    private const double TargetFps = 60.0;
    private const double ReportIntervalSeconds = 0.5;
    private const long NoPendingResize = 0;
    private static readonly double MillisecondsPerTick = 1000.0 / Stopwatch.Frequency;

    private readonly D3D12Swapchain _swapchain;
    private readonly SkiaRenderBackend _backend;
    private readonly GenPlasmaEffect.Instance _effect;
    private readonly IVideoSource? _source;
    private readonly string _sourceSuffix;
    private readonly Action<FrameMetrics> _onMetrics;
    private readonly ManualResetEventSlim _stopSignal = new(false);
    private readonly Thread _thread;
    private readonly double[] _frameTimesMs = new double[RingSize];
    private readonly double[] _sortScratch = new double[RingSize];

    // Plane wraps this loop handed to the backend; released on the render thread, before the bridge unwraps
    // its resources, so Skia never holds an image of a dead ID3D12Resource (spec §3 teardown order).
    private readonly List<GpuTextureRef> _planeWraps = new(8);

    private GpuTextureRef _frameTexture;
    private long _pendingResize;
    private long _frameIndex;
    private long _lastAllocBytes;
    private long _allocBytesInWindow;
    private int _framesInWindow;
    private int _ringIndex;
    private int _ringCount;
    private double _windowStart;
    private bool _started;
    private bool _disposed;

    public RenderLoop(D3D12Swapchain swapchain, SkiaRenderBackend backend, GenPlasmaEffect.Instance effect,
        Action<FrameMetrics> onMetrics, IVideoSource? source = null)
    {
        _swapchain = swapchain ?? throw new ArgumentNullException(nameof(swapchain));
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _effect = effect ?? throw new ArgumentNullException(nameof(effect));
        _onMetrics = onMetrics ?? throw new ArgumentNullException(nameof(onMetrics));
        _source = source;
        _sourceSuffix = BuildSourceSuffix(source);

        // Thread defaults to MTA. The swapchain/backend were created on the UI thread in ViewportHost.Ready;
        // D3D12 device/queue/fence are thread-safe, and all frame work happens exclusively on this loop.
        _thread = new Thread(Run) { IsBackground = true, Name = "OpenVJ render loop" };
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

    /// <summary>Signals the loop and waits up to 2 s for the render thread to leave the frame.</summary>
    public void Stop()
    {
        _stopSignal.Set();
        if (_started && _thread.IsAlive)
            _thread.Join(2000);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Stop();
        _stopSignal.Dispose();
    }

    private void Run()
    {
        Stopwatch clock = Stopwatch.StartNew();
        CreateFrameTarget(_swapchain.Width, _swapchain.Height);
        _lastAllocBytes = GC.GetAllocatedBytesForCurrentThread();
        _windowStart = clock.Elapsed.TotalSeconds;

        while (!_stopSignal.IsSet)
        {
            ApplyPendingResize();

            long frameStart = Stopwatch.GetTimestamp();
            long frameNumber = _frameIndex++;
            IRenderContext render = _backend.BeginFrame();
            VideoFrame frame = default;
            bool acquired = false;
            try
            {
                // Non-blocking pull (spec §6.1): a slow renderer drops frames on the capture side only.
                acquired = _source is not null && _source.TryAcquireLatestFrame(out frame);
                if (acquired && frame.IsValid)
                    ConvertFrame(frame);
                else
                    _effect.Process(new FrameContext(frameNumber, clock.Elapsed.TotalSeconds), render, default, _frameTexture);

                _backend.Present(_frameTexture, OutputTargets.Preview);
            }
            finally
            {
                _backend.EndFrame(render);
                // Spec §5: the pool entry stays busy until the frame has been submitted and presented.
                if (acquired && _source is not null)
                    _source.ReleaseFrame(frame);
            }

            RecordFrame(clock, frameStart);
        }

        foreach (GpuTextureRef wrap in _planeWraps)
            _backend.ReleaseExternalTexture(wrap);
        _planeWraps.Clear();
        _backend.ReleaseTexture(_frameTexture);
        _frameTexture = default;
    }

    /// <summary>Frame pass: the hardware-converted RGBA plane is blitted into the frame texture.</summary>
    private void ConvertFrame(in VideoFrame frame)
        => _backend.BlitExternal(WrapPlane(frame.Texture), _frameTexture);

    /// <summary>
    /// [Command] Wraps one plane of the pool entry into the backend slot universe. The ref carries the native
    /// ID3D12Resource* in NativeHandle (the pool entry id is diagnostic only), so repeated frames of the same
    /// entry hit the backend's wrap cache; each distinct wrap is released on loop teardown.
    /// </summary>
    private GpuTextureRef WrapPlane(in GpuTextureRef plane)
    {
        GpuTextureRef wrapped = _backend.CreateExternalTexture(plane.NativeHandle, plane.Width, plane.Height, plane.Format);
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

    private void CreateFrameTarget(int width, int height)
    {
        _frameTexture = _backend.CreateTexture(width, height, TexturePixelFormat.Rgba8);
        _effect.Initialize(new FrameInfo(width, height, TargetFps, ColorMatrix.Bt709, ColorRange.Full));
    }

    private void ApplyPendingResize()
    {
        long packed = Interlocked.Exchange(ref _pendingResize, NoPendingResize);
        if (packed == NoPendingResize)
            return;

        int width = (int)(packed >> 32);
        int height = (int)(packed & 0xFFFF_FFFF);
        if (width == _swapchain.Width && height == _swapchain.Height)
            return;

        _backend.ReleaseTexture(_frameTexture);
        _frameTexture = default;
        _backend.InvalidateBackBuffers(); // wraps pin the current back-buffer COM objects; ResizeBuffers fails while alive
        _swapchain.Resize(width, height);
        CreateFrameTarget(width, height);
    }

    private void RecordFrame(Stopwatch clock, long frameStart)
    {
        _frameTimesMs[_ringIndex] = (Stopwatch.GetTimestamp() - frameStart) * MillisecondsPerTick;
        _ringIndex = (_ringIndex + 1) % RingSize;
        if (_ringCount < RingSize)
            _ringCount++;

        long allocated = GC.GetAllocatedBytesForCurrentThread();
        _allocBytesInWindow += allocated - _lastAllocBytes;
        _lastAllocBytes = allocated;
        _framesInWindow++;

        double elapsed = clock.Elapsed.TotalSeconds - _windowStart;
        if (elapsed >= ReportIntervalSeconds)
            Report(clock, elapsed);
    }

    private void Report(Stopwatch clock, double elapsedSeconds)
    {
        int frames = _framesInWindow;
        double totalMs = 0;
        for (int i = 0; i < _ringCount; i++)
            totalMs += _frameTimesMs[i];

        FrameMetrics metrics = new(
            frames / elapsedSeconds,
            _ringCount == 0 ? 0 : totalMs / _ringCount,
            Percentile95(),
            frames == 0 ? 0 : _allocBytesInWindow / frames,
            _sourceSuffix);

        _framesInWindow = 0;
        _allocBytesInWindow = 0;
        _windowStart = clock.Elapsed.TotalSeconds;
        _onMetrics(metrics);
    }

    // Scratch buffer is reused so a 2 Hz report never allocates.
    private double Percentile95()
    {
        if (_ringCount == 0)
            return 0;

        for (int i = 0; i < _ringCount; i++)
            _sortScratch[i] = _frameTimesMs[i];
        Array.Sort(_sortScratch, 0, _ringCount);

        int index = Math.Max((int)Math.Ceiling(0.95 * _ringCount) - 1, 0);
        return _sortScratch[index];
    }
}
