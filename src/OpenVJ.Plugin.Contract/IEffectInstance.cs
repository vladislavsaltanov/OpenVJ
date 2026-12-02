namespace OpenVJ.Plugin.Contract;

/// <summary>Live node instance in the graph. Invoked exactly once per frame.</summary>
public interface IEffectInstance : IDisposable
{
    /// <summary>
    /// [Command] Receives every declared parameter in <see cref="IEffect.Params"/> order, already clamped and
    /// already including modulation and auto-driven values. Called once per frame on the render thread; an
    /// instance caches the values and re-packs its uniform block only when a slot actually changed.
    /// </summary>
    void SetParams(ReadOnlySpan<ParamValue> values);

    void Initialize(in FrameInfo frame);                 // frame size, color space
    void Process(in FrameContext ctx, IRenderContext render, GpuTextureRef src, GpuTextureRef dst);
    int HistoryFramesRequired { get; }                   // 0..16 frames for feedback effects
    bool RequiresPersonMask { get; }                     // true only for nodes reading GetMaskTexture()
}
