using System.Diagnostics;
using OpenVJ.Platform.Contract;
using OpenVJ.Plugin.Contract;
using SkiaSharp;

namespace OpenVJ.Platform.Win.Rendering;

/// <summary>
/// Second presentation surface (the monitor output): a flip-model swapchain on the preview's D3D12 device/queue,
/// so the one <see cref="SkiaRenderBackend"/> blits the program frame a second time with the same scaling rule.
/// Never throws into the render loop: the first failure traces once and marks the output unavailable.
/// </summary>
public sealed class WindowsMonitorOutput : IMonitorOutput
{
    private readonly D3D12Swapchain _swapchain;
    private readonly SkiaRenderBackend _backend;
    private readonly SKSurface?[] _surfaces = new SKSurface?[D3D12Swapchain.BufferCount];
    private readonly GRBackendRenderTarget?[] _targets = new GRBackendRenderTarget?[D3D12Swapchain.BufferCount];
    private bool _disposed;

    public WindowsMonitorOutput(D3D12Swapchain sharedHost, SkiaRenderBackend backend, nint hwnd, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(sharedHost);
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));

        // Sync interval 0: the monitor follows the render loop, it never paces it.
        _swapchain = new D3D12Swapchain(hwnd, width, height, sharedHost.DeviceObject, sharedHost.QueueObject, 0);
    }

    public bool IsAvailable { get; private set; } = true;

    public bool Present(GpuTextureRef frame)
    {
        if (_disposed || !IsAvailable)
            return false;

        try
        {
            nint backBuffer = _swapchain.AcquireBackBuffer();
            int index = _swapchain.CurrentIndex;
            if (_surfaces[index] is null)
            {
                _surfaces[index] = _backend.CreateBackBufferSurface(backBuffer, _swapchain.Width, _swapchain.Height,
                    out GRBackendRenderTarget target);
                _targets[index] = target;
            }

            _backend.DrawFrame(frame, _surfaces[index]!, _swapchain.Width, _swapchain.Height);
            _backend.Submit();
            _swapchain.Present();
            return true;
        }
        catch (Exception exception)
        {
            // Degrade, never fail (invariant 8): one trace, then the render loop is done with this output.
            Trace.WriteLine($"[monitor] present failed: {exception.GetType().Name}: {exception.Message}");
            IsAvailable = false;
            ReleaseSurfaces();
            return false;
        }
    }

    public void Resize(int width, int height)
    {
        if (_disposed)
            return;

        // The cached wraps hold references to the current back buffers: drop them, flush them out of Ganesh,
        // then let DXGI resize.
        ReleaseSurfaces();
        _backend.FlushSynchronous();
        _swapchain.Resize(width, height);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        ReleaseSurfaces();
        try
        {
            _backend.FlushSynchronous();
        }
        catch (Exception exception)
        {
            // Teardown continues even when the device is already lost; the swapchain wait below is best-effort too.
            Trace.WriteLine($"[monitor] dispose flush failed: {exception.Message}");
        }

        _swapchain.Dispose();
    }

    // Surfaces first: each one references its render target, and the target's resource is the swapchain's.
    private void ReleaseSurfaces()
    {
        for (int i = 0; i < _surfaces.Length; i++)
        {
            _surfaces[i]?.Dispose();
            _surfaces[i] = null;
            _targets[i]?.Dispose();
            _targets[i] = null;
        }
    }
}
