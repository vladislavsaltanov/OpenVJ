using System.Diagnostics;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// Engine-side effect host: asset paths resolve next to the executable, diagnostics go to the trace log,
/// SkSL is the only shader language this backend compiles and compilation is delegated to the backend cache.
/// Shared by every effect the viewport instantiates.
/// </summary>
internal sealed class EffectHost : IEffectHost
{
    private readonly IRenderBackend _backend;

    public EffectHost(IRenderBackend backend) => _backend = backend ?? throw new ArgumentNullException(nameof(backend));

    public string ResolveAssetPath(string relativePath) => Path.Combine(AppContext.BaseDirectory, relativePath);

    public void Log(string message) => Trace.WriteLine($"[effects] {message}");

    public bool SupportsShaderLanguage(ShaderLanguage language) => language == ShaderLanguage.SkSl;

    public ICompiledShader CompileShader(string source, ShaderLanguage language, ReadOnlySpan<UniformField> layout)
        => _backend.CompileShader(source, language, layout);

    public GpuTextureRef CreateTexture(int width, int height, TexturePixelFormat format)
        => _backend.CreateTexture(width, height, format);

    public void ReleaseTexture(GpuTextureRef texture) => _backend.ReleaseTexture(texture);
}
