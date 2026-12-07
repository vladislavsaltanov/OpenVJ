using OpenVJ.Core.Modulation;

namespace OpenVJ.Core.Scene;

/// <summary>
/// Directed control-domain connection from a control node's output port into either a control node's signal input
/// port or a target node's parameter (TZ §3.3). Immutable and JSON-friendly.
/// <para>
/// When targeting a signal input port (<c>FromPortId</c> -> <c>ToTargetId</c> port), <see cref="Amount"/>/<see cref="Offset"/>
/// default to unity pass-through (<c>Amount = 1, Bipolar = false</c>). When targeting a node parameter, the signal
/// passes through <c>[RangeMin, RangeMax]</c> -> <see cref="Curve"/> -> signed/unipolar -> <c>* Amount + Offset</c>.
/// </para>
/// </summary>
public sealed record ControlEdge(
    string FromInstanceId,
    string FromPortId,
    string ToInstanceId,
    string ToTargetId,
    int TargetComponent = 0,
    float Amount = 1f,
    float Offset = 0f,
    float RangeMin = 0f,
    float RangeMax = 1f,
    ModCurve Curve = ModCurve.Linear,
    bool Bipolar = false,
    bool Bypass = false,
    bool Invert = false)
{
    /// <summary>[Query] Unity/unipolar edge into an explicit control-node signal port.</summary>
    public static ControlEdge ForPort(string fromInstanceId, string fromPortId, string toInstanceId, string toTargetId)
        => new(fromInstanceId, fromPortId, toInstanceId, toTargetId);

    /// <summary>[Query] Modulation edge into a node parameter: half depth, signed range.</summary>
    public static ControlEdge ForParam(string fromInstanceId, string fromPortId, string toInstanceId, string toTargetId,
        int targetComponent = 0)
        => new(fromInstanceId, fromPortId, toInstanceId, toTargetId, targetComponent, Amount: 0.5f, Bipolar: true);
}
