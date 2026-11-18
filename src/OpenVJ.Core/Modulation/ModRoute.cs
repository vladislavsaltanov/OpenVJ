namespace OpenVJ.Core.Modulation;

/// <summary>
/// One target of a <see cref="ModSource"/> (spec phase-1 modulation v2): every knob the owner asked for per
/// parameter, so the same source can hit many params at different depths. Immutable and JSON-friendly.
/// <para>
/// <see cref="TargetAddress"/> is <c>"{instanceId}/{paramId}"</c>; <see cref="Component"/> is the declaration's
/// slot <c>0..3</c> (X/Y/Z/W). The route normalizes the source into <c>0..1</c>, maps it through the
/// <c>[RangeMin, RangeMax]</c> window, applies <see cref="Curve"/>, then swings ±<c>span/2</c>
/// (<see cref="Bipolar"/>) or 0..+<c>span</c>, scaled by <see cref="Depth"/> and clamped by the declaration.
/// </para>
/// </summary>
public sealed record ModRoute(
    string SourceId,
    string TargetAddress,
    int Component = 0,
    float Depth = 0.5f,
    float RangeMin = 0f,
    float RangeMax = 1f,
    ModCurve Curve = ModCurve.Linear,
    bool Bipolar = true);
