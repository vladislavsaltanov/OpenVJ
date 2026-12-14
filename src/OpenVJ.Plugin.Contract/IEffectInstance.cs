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

    /// <summary>
    /// [Command] Multi-input pass entry point driven by <see cref="IEffect.InputPorts"/> order. Unwired ports
    /// pass an invalid <see cref="GpuTextureRef"/>; default delegates to single-input <see cref="Process"/>.
    /// </summary>
    void ProcessMulti(in FrameContext ctx, IRenderContext render, ReadOnlySpan<GpuTextureRef> inputs, GpuTextureRef dst)
        => Process(in ctx, render, inputs.Length > 0 ? inputs[0] : default, dst);

    /// <summary>
    /// [Command] Supplies node-level <see cref="GradientValue"/> overrides when the scene or a gradient stops
    /// change; default no-op for effects without <see cref="ParamType.Gradient"/> parameters.
    /// </summary>
    void SetGradients(IReadOnlyDictionary<string, GradientValue>? gradients) { }

    /// <summary>
    /// [Command] Supplies the author-written body and declared argument names of a custom function node when the
    /// node's custom data changes (or when the instance is created); default no-op for built-in effects.
    /// </summary>
    void SetCustom(string? code, string? inputName, IReadOnlyList<string>? argNames) { }

    int HistoryFramesRequired { get; }                   // 0..16 frames for feedback effects
    bool RequiresPersonMask { get; }                     // true only for nodes reading GetMaskTexture()
}
