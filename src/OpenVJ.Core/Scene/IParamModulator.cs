using OpenVJ.Plugin.Contract;

namespace OpenVJ.Core.Scene;

/// <summary>
/// Per-frame parameter modulation hook (spec §7.3). The scheduler resolves a node's values through
/// <see cref="ParamLayout"/> and then offers them here, so a modulator only ever adds an offset to values that
/// already respect defaults, node overrides and clamping. Implementations live outside Core (Core must not
/// reference the control assembly) and run on the render thread: no allocation, no I/O, no exceptions.
/// </summary>
public interface IParamModulator
{
    /// <summary>
    /// [Query] Applies this frame's modulation for one step, in place. <paramref name="nodeIndex"/> is the index in
    /// <see cref="SceneGraph.Nodes"/>, which is also the address the preset and the UI use.
    /// </summary>
    void Modulate(int nodeIndex, ParamLayout layout, Span<ParamValue> values, in FrameContext ctx);
}
