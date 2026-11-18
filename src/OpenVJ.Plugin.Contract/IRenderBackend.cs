namespace OpenVJ.Plugin.Contract;

/// <summary>Render backend abstraction — the seam for a future D3D11/Metal migration.</summary>
public interface IRenderBackend : IDisposable
{
    GpuTextureRef CreateTexture(int width, int height, TexturePixelFormat format);
    void ReleaseTexture(GpuTextureRef texture);
    ICompiledShader CompileShader(string shaderSource, ShaderLanguage lang, ReadOnlySpan<UniformField> layout);
    IRenderContext BeginFrame();
    void EndFrame(IRenderContext context);
    void Present(GpuTextureRef frame, OutputTargets targets);
}
