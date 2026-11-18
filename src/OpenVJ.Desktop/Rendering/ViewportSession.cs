using System.Diagnostics;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// Owns the GPU object graph for one native viewport (swapchain -> backend -> render loop) and tears it
/// down in reverse order. Lives outside MainWindow.axaml.cs so the UI file never names a backend type.
/// </summary>
internal sealed class ViewportSession : IDisposable
{
    private readonly D3D12Swapchain _swapchain;
    private readonly SkiaRenderBackend _backend;
    private readonly RenderLoop _loop;
    private bool _disposed;

    public ViewportSession(nint childHwnd, int width, int height, Action<FrameMetrics> onMetrics)
    {
        _swapchain = new D3D12Swapchain(childHwnd, width, height);
        _backend = new SkiaRenderBackend(_swapchain);

        GenPlasmaEffect effect = new((source, language, layout) => _backend.CompileShader(source, language, layout));
        IEffectInstance instance = effect.Create(new EffectHost());

        _loop = new RenderLoop(_swapchain, _backend, (GenPlasmaEffect.Instance)instance, onMetrics);
        _loop.Start();
    }

    public void RequestResize(int width, int height) => _loop.RequestResize(width, height);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _loop.Dispose();
        _backend.Dispose();
        _swapchain.Dispose();
    }

    private sealed class EffectHost : IEffectHost
    {
        public string ResolveAssetPath(string relativePath) => Path.Combine(AppContext.BaseDirectory, relativePath);

        public void Log(string message) => Trace.WriteLine($"[effects] {message}");

        // Skia is the only backend in step 2, and SkSL is its shader language.
        public bool SupportsShaderLanguage(ShaderLanguage language) => language == ShaderLanguage.SkSl;
    }
}
