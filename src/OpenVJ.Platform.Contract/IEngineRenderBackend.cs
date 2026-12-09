using OpenVJ.Plugin.Contract;

namespace OpenVJ.Platform.Contract;

/// <summary>
/// Engine-side render backend the frame loop and scene adapters drive. <see cref="IRenderBackend"/> is the
/// plugin-facing surface; this one adds the shell-only operations (history, temps, mask bus, readbacks) so the
/// loop names no concrete Skia/D3D type and a second platform backend can implement the same contract.
/// </summary>
public interface IEngineRenderBackend : IRenderBackend
{
    GpuTextureRef MaskTexture { get; }

    GpuTextureRef CreateDrawableTarget(nint resource12, int width, int height, TexturePixelFormat format);

    void Submit();

    void FlushSynchronous();

    void PurgeUnlockedResources();

    void InvalidateBackBuffers();

    GpuTextureRef RentTempTexture(int width, int height, TexturePixelFormat format);

    GpuTextureRef CreateExternalTexture(nint resource, int width, int height, TexturePixelFormat format);

    void ReleaseExternalTexture(GpuTextureRef texture);

    void SetCurrentInput(GpuTextureRef frame);

    /// <summary>[Command] Copies the deck output into its history ring, sized to <paramref name="requiredFrames"/>.</summary>
    void CommitHistory(DeckSlot deck, GpuTextureRef frame, int requiredFrames);

    GpuTextureRef HistoryFrame(DeckSlot deck, int framesAgo);

    void ResetHistory();

    void ReleaseHistory(DeckSlot deck);

    void DrawShader(ICompiledShader shader, GpuTextureRef target, ReadOnlySpan<byte> uniformBlock);

    void Blit(GpuTextureRef source, GpuTextureRef target, BlendMode blend);

    void Clear(GpuTextureRef target);

    void Merge(GpuTextureRef target, ReadOnlySpan<GpuTextureRef> inputs, BlendMode blend, float opacity,
        bool swapInputs);

    void UploadMask(ReadOnlySpan<byte> r8, int size);

    /// <summary>[Command] Publishes a rectangular CPU R8 mask onto the mask bus slot without GPU frame copies.</summary>
    void UploadMask(ReadOnlySpan<byte> r8, int width, int height);

    /// <summary>[Command] Uploads tightly packed premultiplied RGBA8888 pixels into an existing RGBA8 render target.</summary>
    void UploadRgba(GpuTextureRef target, ReadOnlySpan<byte> premulRgba, int width, int height);

    void ApplyMask(GpuTextureRef destination, GpuTextureRef mask);

    void CaptureRgb256(GpuTextureRef source, Span<byte> rgb, int size);

    /// <summary>
    /// [Command] Reads a small aspect-fitted RGBA8888 thumbnail of <paramref name="source"/> into
    /// <paramref name="rgba"/> (letterboxed on opaque black, row-major, unpremultiplied). This is the second
    /// sanctioned readback next to the 256x256 mask feed: it never feeds the frame path and is budgeted by the
    /// caller's per-frame capture count.
    /// <para>
    /// The default implementation returns <c>false</c> — "this backend has no thumbnail support" — so every fake
    /// and test backend keeps compiling and the UI simply shows no preview (degrade, never fail).
    /// </para>
    /// </summary>
    bool TryCaptureRgba(GpuTextureRef source, Span<byte> rgba, int width, int height) => false;

    void DebugCaptureRgba(GpuTextureRef source, Span<byte> rgba, int size);

    void DrawPass(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination,
        ReadOnlySpan<byte> uniformBlock);

    void DrawPass2(ICompiledShader shader, GpuTextureRef source, GpuTextureRef history,
        GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock);

    void DrawPassHistory(ICompiledShader shader, GpuTextureRef source, ReadOnlySpan<GpuTextureRef> history,
        GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock);

    /// <summary>
    /// [Command] Binds up to 4 input textures (or their 1x1 fallback slots) to <c>srcTex0</c>.. <c>srcTex3</c>.
    /// </summary>
    void DrawPassMulti(ICompiledShader shader, ReadOnlySpan<GpuTextureRef> sources,
        ReadOnlySpan<PortFallbackKind> fallbacks, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
        => DrawPass(shader, sources.Length > 0 ? sources[0] : default, destination, uniformBlock);

    void BlitExternal(GpuTextureRef source, GpuTextureRef destination);

    /// <summary>[Query] Mean swapchain back-buffer fence-wait time (BeginFrame blocking attribution); 0 on fakes.</summary>
    double SwapchainAcquireWaitAvgMs => 0;

    /// <summary>[Query] Mean DXGI Present call duration; 0 on fakes.</summary>
    double SwapchainPresentAvgMs => 0;
}
