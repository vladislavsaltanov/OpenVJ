using System.Diagnostics;
using OpenVJ.Core.Capture;
using OpenVJ.Platform.Contract;
using OpenVJ.Platform.Win.Decode;
using OpenVJ.Platform.Win.Encode;

namespace OpenVJ.Platform.Win.Capture;

/// <summary>
/// Windows capture rig: one 11on12 bridge for the live camera/synthetic pool and one dedicated bridge per open
/// video file source (disposed with the source after its decode thread settles). The session owns the lifecycle
/// through <see cref="ICaptureRig"/>; a machine without a camera degrades to the synthetic source here.
/// </summary>
public sealed class WindowsCaptureRig : ICaptureRig
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HardwareOpenTimeout = TimeSpan.FromMilliseconds(3500);
    private static readonly TimeSpan SoftwareOpenTimeout = TimeSpan.FromSeconds(4);

    private readonly nint _adapter;
    private readonly nint _device;
    private readonly nint _queue;
    private readonly D3D11On12Bridge _bridge;
    private readonly IVideoSource _source;
    private bool _disposed;

    public WindowsCaptureRig(nint adapter, nint device, nint queue, int captureWidth = 0, int captureHeight = 0)
    {
        _adapter = adapter;
        _device = device;
        _queue = queue;
        (int targetWidth, int targetHeight) = ResolveCaptureSize(captureWidth, captureHeight);

        // One device universe (spec §1): Media Foundation writes the NV12 pool through the 11On12 bridge over the
        // same D3D12 adapter/device/queue Skia renders with, so a captured frame never crosses the CPU.
        // Pick the camera's native mode (or synthetic at the target) before sizing the pool: a fixed 720p pool
        // forced every 1080p camera/synthetic frame through a bilinear upscale before effects and encoding.
        (int Width, int Height)? cameraMode = MfCameraSource.TryProbeBestNv12Mode(targetWidth, targetHeight);
        (int width, int height) = cameraMode ?? (targetWidth, targetHeight);
        D3D11On12Bridge bridge = new(adapter, device, queue, width, height);
        IVideoSource? camera = null;
        try
        {
            if (cameraMode is not null)
            {
                (camera, (int Width, int Height)? mismatch) = TryStartCamera(bridge, width, height);
                if (mismatch is { } negotiated && (negotiated.Width != width || negotiated.Height != height))
                {
                    // Probe and the real DXGI-managed reader disagreed (or the device changed modes):
                    // rebuild the pool at the negotiated geometry and retry the camera once.
                    Trace.WriteLine($"[capture] camera negotiated {negotiated.Width}x{negotiated.Height} after probing {width}x{height}; rebuilding pool.");
                    bridge.Dispose();
                    width = negotiated.Width;
                    height = negotiated.Height;
                    bridge = new D3D11On12Bridge(adapter, device, queue, width, height);
                    (camera, _) = TryStartCamera(bridge, width, height);
                }
            }

            // shortcut: the pool follows the saved record resolution at startup; changing to a larger
            // record size mid-session reuses this pool until the next app start (only affects >1080p).
            if (camera is null && (width != targetWidth || height != targetHeight))
            {
                bridge.Dispose();
                width = targetWidth;
                height = targetHeight;
                bridge = new D3D11On12Bridge(adapter, device, queue, width, height);
            }

            _bridge = bridge;
            _source = camera ?? StartSynthetic(bridge);
        }
        catch
        {
            camera?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            bridge.Dispose();
            throw;
        }
    }

    /// <summary>[Query] Resolves the capture pool target: even requested size, or 1080p when unset/invalid.</summary>
    internal static (int Width, int Height) ResolveCaptureSize(int captureWidth, int captureHeight)
    {
        const int defaultWidth = 1920;
        const int defaultHeight = 1080;
        const int maxWidth = 7680;
        const int maxHeight = 4320;
        if (captureWidth < 16 || captureHeight < 16)
            return (defaultWidth, defaultHeight);

        return (Math.Clamp(captureWidth & ~1, 16, maxWidth), Math.Clamp(captureHeight & ~1, 16, maxHeight));
    }

    public IVideoSource Source => _source;

    /// <summary>Creates the record path on this rig's 11on12 bridge; the platform rig is the only caller.</summary>
    internal IVideoEncoder CreateVideoEncoder(IEngineRenderBackend backend, bool preferHardware = true, int bitrateKbps = 0)
    {
        ArgumentNullException.ThrowIfNull(backend);
        return new WindowsVideoEncoder(_bridge, backend, _adapter, preferHardware, bitrateKbps);
    }

    /// <summary>Creates the ffmpeg record path on this rig's bridge/adapter; the platform rig is the only caller.</summary>
    internal IVideoEncoder CreateFfmpegVideoEncoder(IEngineRenderBackend backend, FfmpegVideoOptions options)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(options);
        return new FfmpegVideoEncoder(_bridge, backend, _adapter, options);
    }

    public async Task<IVideoSource> CreateFileSourceAsync(string path, bool offline, bool startPaused,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        cancellationToken.ThrowIfCancellationRequested();

        (int width, int height) = await ProbeSizeBoundedAsync(path, cancellationToken).ConfigureAwait(false);

        // Try hardware-accelerated decode first under a short timeout so a wedged MFT triggers software fallback.
        try
        {
            return await TryStartFileSourceAsync(
                path, width, height, offline, startPaused,
                useHardwareDecode: true, HardwareOpenTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception hardwareFailure)
        {
            Trace.WriteLine($"[capture] hardware file decode failed/timed out ({hardwareFailure.GetType().Name}: {hardwareFailure.Message}); falling back to software reader.");
        }

        // Software reader fallback (no IMFDXGIDeviceManager / hardware transforms; uploads via system-memory NV12).
        return await TryStartFileSourceAsync(
            path, width, height, offline, startPaused,
            useHardwareDecode: false, SoftwareOpenTimeout, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IVideoSource> TryStartFileSourceAsync(
        string path, int width, int height, bool offline, bool startPaused,
        bool useHardwareDecode, TimeSpan timeout, CancellationToken cancellationToken)
    {
        D3D11On12Bridge decodeBridge = new(_adapter, _device, _queue, width, height);
        MfVideoFileSource source = new(
            decodeBridge, path, offline: offline, startPaused: startPaused,
            useHardwareDecode: useHardwareDecode, ownsBridge: true);

        Task? startTask = null;
        try
        {
            startTask = source.StartAsync(SourceSettings.Default720p, cancellationToken);
            await startTask.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return source;
        }
        catch
        {
            // Never dispose decodeBridge while a timed-out MF decode thread may still hold COM pointers to it:
            // wait for startTask to settle on the pool, then DisposeAsync disposes source + owned bridge safely.
            _ = CleanupFailedSourceAsync(startTask, source, decodeBridge);
            throw;
        }
    }

    private static async Task CleanupFailedSourceAsync(Task? startTask, MfVideoFileSource source, D3D11On12Bridge bridge)
    {
        if (startTask is not null)
        {
            try
            {
                await startTask.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // Observe late failure so no UnobservedTaskException fires.
                Trace.WriteLine($"[capture] stale file open settled with error: {exception.Message}");
            }
        }

        try
        {
            await source.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"[capture] stale file source cleanup failed: {exception.Message}");
            try { bridge.Dispose(); } catch { }
        }
    }

    private static async Task<(int Width, int Height)> ProbeSizeBoundedAsync(string path, CancellationToken cancellationToken)
    {
        Task<(int Width, int Height)> probeTask = Task.Run(() =>
            ProbeFileSize(path, out int nativeWidth, out int nativeHeight)
                ? (nativeWidth, nativeHeight)
                : (SourceSettings.Default720p.Width, SourceSettings.Default720p.Height),
            cancellationToken);

        try
        {
            return await probeTask.WaitAsync(ProbeTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = probeTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw;
        }
        catch (Exception exception)
        {
            _ = probeTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            Trace.WriteLine($"[capture] bounded size probe fell back to 720p for {path}: {exception.Message}");
            return (SourceSettings.Default720p.Width, SourceSettings.Default720p.Height);
        }
    }

    public void ReleaseFileSource(IVideoSource source)
    {
        ArgumentNullException.ThrowIfNull(source);

        // Teardown must continue even when a decoder refuses to stop: the import failure is already on its way out.
        try
        {
            RunDetached(() => source.DisposeAsync().AsTask());
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"[decode] teardown failed: {exception.Message}");
        }
    }

    public bool TryProbeFileSize(string path, out int width, out int height)
        => ProbeFileSize(path, out width, out height);

    /// <summary>Opens the file's own audio track; null when it has none, so the pass renders video only.</summary>
    public IAudioFileSource? CreateFileAudioSource(string path)
        => MfAudioFileSource.TryOpen(path, out MfAudioFileSource? source) ? source : null;

    /// <summary>Headless probe shared by the seam and the missing-file test: it never creates a device.</summary>
    internal static bool ProbeFileSize(string path, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            return MfVideoFileSource.TryProbeFrameSize(path, out width, out height);
        }
        catch (Exception exception)
        {
            // The probe contract is a boolean: a broken file must not abort the import.
            Trace.WriteLine($"[capture] probe failed for {path}: {exception.Message}");
            width = 0;
            height = 0;
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            await _source.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"[capture] source teardown failed: {exception.Message}");
        }

        _bridge.Dispose();
    }

    /// <summary>
    /// Opens the camera at the pool's negotiated NV12 geometry; null when no device exists (spec §4), so the
    /// caller starts the synthetic pattern at the same size. Both sources write the identical pool, so the
    /// render path is blind to which one won.
    /// </summary>
    private static (IVideoSource? Source, (int Width, int Height)? Mismatch) TryStartCamera(
        D3D11On12Bridge bridge, int width, int height)
    {
        MfCameraSource camera = new(bridge);
        try
        {
            RunDetached(() => camera.StartAsync(new SourceSettings(width, height, 60), CancellationToken.None));
            return (camera, null);
        }
        catch (CameraModeMismatchException mismatch)
        {
            DisposeCamera(camera);
            return (null, (mismatch.Width, mismatch.Height));
        }
        catch (Exception failure)
        {
            Trace.WriteLine($"[capture] camera unavailable ({failure.GetType().Name}: {failure.Message}); using the synthetic NV12 source at the capture size.");
            DisposeCamera(camera);
            return (null, null);
        }
    }

    private static void DisposeCamera(MfCameraSource camera)
    {
        try
        {
            RunDetached(() => camera.DisposeAsync().AsTask());
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"[capture] camera teardown after failed start failed: {exception.Message}");
        }
    }

    private static IVideoSource StartSynthetic(D3D11On12Bridge bridge)
    {
        SyntheticNv12Source synthetic = new(bridge);
        RunDetached(() => synthetic.StartAsync(
            new SourceSettings(bridge.Width, bridge.Height, 60), CancellationToken.None));
        return synthetic;
    }

    // Source lifecycle runs on the pool: Media Foundation blocks and may await inside StartAsync/DisposeAsync,
    // so the UI thread must never be the one waiting on a continuation it would have to resume itself.
    private static void RunDetached(Func<Task> operation) => Task.Run(operation).GetAwaiter().GetResult();
}
