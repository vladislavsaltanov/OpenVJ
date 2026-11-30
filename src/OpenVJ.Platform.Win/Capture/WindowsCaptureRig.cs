using System.Diagnostics;
using OpenVJ.Core.Capture;
using OpenVJ.Platform.Contract;
using OpenVJ.Platform.Win.Decode;
using OpenVJ.Platform.Win.Encode;

namespace OpenVJ.Platform.Win.Capture;

/// <summary>
/// Windows capture rig: one 11on12 bridge for the live camera/synthetic pool and one bridge per file geometry.
/// The session owns the lifecycle through <see cref="ICaptureRig"/>; the decoder's bridge choice stays platform
/// code (spec §3, §9.1), and a machine without a camera degrades to the synthetic source here.
/// </summary>
public sealed class WindowsCaptureRig : ICaptureRig
{
    private readonly nint _adapter;
    private readonly nint _device;
    private readonly nint _queue;
    private readonly D3D11On12Bridge _bridge;
    private readonly IVideoSource _source;
    private readonly Dictionary<(int Width, int Height), D3D11On12Bridge> _fileBridges = new();
    private bool _disposed;

    public WindowsCaptureRig(nint adapter, nint device, nint queue)
    {
        _adapter = adapter;
        _device = device;
        _queue = queue;
        // One device universe (spec §1): Media Foundation writes the NV12 pool through the 11On12 bridge over the
        // same D3D12 adapter/device/queue Skia renders with, so a captured frame never crosses the CPU.
        _bridge = new D3D11On12Bridge(adapter, device, queue);
        _source = StartSource(_bridge);
    }

    public IVideoSource Source => _source;

    /// <summary>Creates the record path on this rig's 11on12 bridge; the platform rig is the only caller.</summary>
    internal IVideoEncoder CreateVideoEncoder(IEngineRenderBackend backend, bool preferHardware = true)
    {
        ArgumentNullException.ThrowIfNull(backend);
        return new WindowsVideoEncoder(_bridge, backend, _adapter, preferHardware);
    }

    public IVideoSource CreateFileSource(string path, bool offline, bool startPaused)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        // The decoder configures its NV12 output type at the bridge geometry, so the bridge must match the file's
        // native size; the geometry cache bounds the extra pool.
        D3D11On12Bridge decodeBridge = GetOrCreateFileBridge(path);
        MfVideoFileSource source = new(decodeBridge, path, offline: offline, startPaused: startPaused);
        try
        {
            RunDetached(() => source.StartAsync(SourceSettings.Default720p, CancellationToken.None));
        }
        catch
        {
            RunDetached(() => source.DisposeAsync().AsTask());
            throw;
        }

        return source;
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

        foreach (D3D11On12Bridge fileBridge in _fileBridges.Values)
            fileBridge.Dispose();
        _fileBridges.Clear();
        _bridge.Dispose();
    }

    private D3D11On12Bridge GetOrCreateFileBridge(string path)
    {
        int width = SourceSettings.Default720p.Width;
        int height = SourceSettings.Default720p.Height;
        if (ProbeFileSize(path, out int nativeWidth, out int nativeHeight))
        {
            width = nativeWidth;
            height = nativeHeight;
        }

        if (_fileBridges.TryGetValue((width, height), out D3D11On12Bridge? existing))
            return existing;

        D3D11On12Bridge created = new(_adapter, _device, _queue, width, height);
        _fileBridges.Add((width, height), created);
        return created;
    }

    /// <summary>
    /// Opens the camera path and degrades to the synthetic NV12 pattern when no device exists (spec §4).
    /// Both sources write the identical pool, so the render path is blind to which one won.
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
}
