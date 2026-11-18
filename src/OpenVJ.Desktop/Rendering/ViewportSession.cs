using System.Diagnostics;
using OpenVJ.Core.Capture;
using OpenVJ.Effects;
using OpenVJ.Platform.Win.Capture;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// Owns the GPU object graph for one native viewport (swapchain -> backend -> capture rig -> render loop) and
/// tears it down in reverse order. Lives outside MainWindow.axaml.cs so the UI file never names a backend type.
/// </summary>
internal sealed class ViewportSession : IDisposable
{
    private readonly D3D12Swapchain _swapchain;
    private readonly SkiaRenderBackend _backend;
    private readonly D3D11On12Bridge _bridge;
    private readonly IVideoSource _source;
    private readonly RenderLoop _loop;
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

        GenPlasmaEffect effect = new((source, language, layout) => _backend.CompileShader(source, language, layout));
        IEffectInstance instance = effect.Create(new EffectHost());

        _loop = new RenderLoop(_swapchain, _backend, (GenPlasmaEffect.Instance)instance, onMetrics, _source);
        _loop.Start();
    }

    public void RequestResize(int width, int height) => _loop.RequestResize(width, height);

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
        try
        {
            RunDetached(() => _source.DisposeAsync().AsTask());
        }
        catch (Exception exception)
        {
            // Teardown continues: a capture-side failure must never strand the swapchain or the bridge.
            Trace.WriteLine($"[capture] source teardown failed: {exception.Message}");
        }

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

    private sealed class EffectHost : IEffectHost
    {
        public string ResolveAssetPath(string relativePath) => Path.Combine(AppContext.BaseDirectory, relativePath);

        public void Log(string message) => Trace.WriteLine($"[effects] {message}");

        // Skia is the only backend in step 2, and SkSL is its shader language.
        public bool SupportsShaderLanguage(ShaderLanguage language) => language == ShaderLanguage.SkSl;
    }
}
