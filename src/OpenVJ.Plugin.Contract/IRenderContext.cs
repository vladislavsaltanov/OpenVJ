namespace OpenVJ.Plugin.Contract;

/// <summary>Render-pass context supplied by the engine to the effect.</summary>
public interface IRenderContext
{
    GpuTextureRef GetHistoryFrame(int framesAgo); // 0 = current input, 1..16 = history ring
    GpuTextureRef GetMaskTexture();               // R8 mask from the mask bus (white 1x1 when inactive)

    /// <summary>Rents a temp texture from the pool for the current frame (released in EndFrame).</summary>
    GpuTextureRef RentTempTexture(int width, int height, TexturePixelFormat format = TexturePixelFormat.Rgba8);

    void DrawShader(ICompiledShader shader, GpuTextureRef target, ReadOnlySpan<byte> uniformBlock);

    /// <summary>
    /// One fullscreen pass: binds <paramref name="source"/> to the shader child named <c>srcTex</c> and draws
    /// over the whole <paramref name="destination"/>. This is the seam every catalog effect draws through.
    /// </summary>
    void DrawPass(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination,
        ReadOnlySpan<byte> uniformBlock);

    /// <summary>
    /// Two-child pass for feedback effects (spec §7.4): binds <paramref name="source"/> to <c>srcTex</c> and
    /// <paramref name="history"/> to <c>histTex</c>. A missing history texture is bound as the source, so a
    /// feedback node on its first frame renders like its input instead of failing.
    /// </summary>
    void DrawPass2(ICompiledShader shader, GpuTextureRef source, GpuTextureRef history,
        GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock);

    /// <summary>
    /// Multi-child feedback pass: binds <paramref name="source"/> to <c>srcTex</c> and history span order to
    /// <c>histTex</c>, <c>histTex2</c> .. <c>histTex16</c>. Missing history entries bind the source.
    /// </summary>
    void DrawPassHistory(ICompiledShader shader, GpuTextureRef source, ReadOnlySpan<GpuTextureRef> history,
        GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock);

    /// <summary>
    /// Multi-input fullscreen pass: binds each entry of <paramref name="sources"/> (or its declared 1x1
    /// <paramref name="fallbacks"/> texture when invalid) to shader children <c>srcTex0</c>.. <c>srcTex3</c>.
    /// </summary>
    void DrawPassMulti(ICompiledShader shader, ReadOnlySpan<GpuTextureRef> sources,
        ReadOnlySpan<PortFallbackKind> fallbacks, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
        => DrawPass(shader, sources.Length > 0 ? sources[0] : default, destination, uniformBlock);

    void Blit(GpuTextureRef source, GpuTextureRef target, BlendMode blend = BlendMode.Normal);

    /// <summary>
    /// Clears a texture to transparent black. A freshly rented slot still holds a previous frame's pixels, so
    /// a node with no usable producer must clear its output instead of presenting stale garbage.
    /// </summary>
    void Clear(GpuTextureRef target);

    /// <summary>
    /// <c>core.merge</c> (spec §7.4): port order is the span order. Port 1 is written flat, ports 2..N blend
    /// into it with <paramref name="blend"/> at <paramref name="opacity"/>. <paramref name="swapInputs"/>
    /// reverses the span first. Empty span leaves <paramref name="target"/> untouched; one input is a blit.
    /// </summary>
    void Merge(GpuTextureRef target, ReadOnlySpan<GpuTextureRef> inputs, BlendMode blend, float opacity,
        bool swapInputs);
}
