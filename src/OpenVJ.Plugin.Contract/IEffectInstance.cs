namespace OpenVJ.Plugin.Contract;

/// <summary>Live node instance in the graph. Invoked exactly once per frame.</summary>
public interface IEffectInstance : IDisposable
{
    void Initialize(in FrameInfo frame);                 // frame size, color space
    void Process(in FrameContext ctx, IRenderContext render, GpuTextureRef src, GpuTextureRef dst);
    int HistoryFramesRequired { get; }                   // 0..16 frames for feedback effects
    bool RequiresPersonMask { get; }                     // true only for nodes reading GetMaskTexture()
}
