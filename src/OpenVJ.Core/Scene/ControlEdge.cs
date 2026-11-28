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
    float Amount = 0.5f,
    float Offset = 0f,
    float RangeMin = 0f,
    float RangeMax = 1f,
    ModCurve Curve = ModCurve.Linear,
    bool Bipolar = true,
    bool Bypass = false);
