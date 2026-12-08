using OpenVJ.Control.Banks;
using OpenVJ.Platform.Contract;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Platform.Win.Rendering;

/// <summary>
/// Engine-side render context for one frame. It is a thin adapter: the backend owns the slot table,
/// the temp pool and the surfaces, so no Skia type ever reaches an effect.
/// </summary>
internal sealed class RenderFrameContext : IRenderContext, IDeckHistoryPort
{
    private readonly SkiaRenderBackend _backend;
    private Deck _activeDeck;

    public RenderFrameContext(SkiaRenderBackend backend)
        => _backend = backend ?? throw new ArgumentNullException(nameof(backend));

    public void BeginDeckHistory(Deck deck) => _activeDeck = deck;

    public void CommitDeckHistory(Deck deck, GpuTextureRef frame, int requiredFrames) => _backend.CommitHistory(ToSlot(deck), frame, requiredFrames);

    public void ReleaseDeckHistory(Deck deck) => _backend.ReleaseHistory(ToSlot(deck));

    // History 0 is the raw input the shell published, 1..16 are the active deck's ring frames; an invalid ref
    // means "no history yet" and effects must treat it that way (degrade, never fail).
    public GpuTextureRef GetHistoryFrame(int framesAgo) => _backend.HistoryFrame(ToSlot(_activeDeck), framesAgo);

    private static DeckSlot ToSlot(Deck deck) => deck == Deck.A ? DeckSlot.A : DeckSlot.B;

    public GpuTextureRef GetMaskTexture() => _backend.MaskTexture;

    public GpuTextureRef RentTempTexture(int width, int height, TexturePixelFormat format = TexturePixelFormat.Rgba8)
        => _backend.RentTempTexture(width, height, format);

    public void DrawShader(ICompiledShader shader, GpuTextureRef target, ReadOnlySpan<byte> uniformBlock)
        => _backend.DrawShader(shader, target, uniformBlock);

    public void DrawPass(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination,
        ReadOnlySpan<byte> uniformBlock)
        => _backend.DrawPass(shader, source, destination, uniformBlock);

    public void DrawPass2(ICompiledShader shader, GpuTextureRef source, GpuTextureRef history,
        GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
        => _backend.DrawPass2(shader, source, history, destination, uniformBlock);

    public void DrawPassHistory(ICompiledShader shader, GpuTextureRef source,
        ReadOnlySpan<GpuTextureRef> history, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
        => _backend.DrawPassHistory(shader, source, history, destination, uniformBlock);

    public void DrawPassMulti(ICompiledShader shader, ReadOnlySpan<GpuTextureRef> sources,
        ReadOnlySpan<PortFallbackKind> fallbacks, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
        => _backend.DrawPassMulti(shader, sources, fallbacks, destination, uniformBlock);

    public void Blit(GpuTextureRef source, GpuTextureRef target, BlendMode blend = BlendMode.Normal)
        => _backend.Blit(source, target, blend);

    public void Clear(GpuTextureRef target) => _backend.Clear(target);

    public void Merge(GpuTextureRef target, ReadOnlySpan<GpuTextureRef> inputs, BlendMode blend, float opacity,
        bool swapInputs)
        => _backend.Merge(target, inputs, blend, opacity, swapInputs);
}
