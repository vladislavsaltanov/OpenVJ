using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// Engine-side render context for one frame. It is a thin adapter: the backend owns the slot table,
/// the temp pool and the surfaces, so no Skia type ever reaches an effect.
/// </summary>
internal sealed class RenderFrameContext : IRenderContext
{
    private readonly SkiaRenderBackend _backend;

    public RenderFrameContext(SkiaRenderBackend backend)
        => _backend = backend ?? throw new ArgumentNullException(nameof(backend));

    // ponytail: no history ring until the feedback phase; effects that ask for history get an invalid ref.
    public GpuTextureRef GetHistoryFrame(int framesAgo) => default;

    public GpuTextureRef GetMaskTexture() => _backend.MaskTexture;

    public GpuTextureRef RentTempTexture(int width, int height, TexturePixelFormat format = TexturePixelFormat.Rgba8)
        => _backend.RentTempTexture(width, height, format);

    public void DrawShader(ICompiledShader shader, GpuTextureRef target, ReadOnlySpan<byte> uniformBlock)
        => _backend.DrawShader(shader, target, uniformBlock);

    public void Blit(GpuTextureRef source, GpuTextureRef target, BlendMode blend = BlendMode.Normal)
        => _backend.Blit(source, target, blend);
}
