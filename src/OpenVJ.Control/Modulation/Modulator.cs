namespace OpenVJ.Control.Modulation;

/// <summary>
/// One modulation route (spec §7.3): a shape added to one component of one declared parameter. Immutable and
/// JSON-friendly, so a preset stores exactly what the editor shows.
/// <para>
/// <see cref="TargetAddress"/> is <c>"{instanceId}/{paramId}"</c>; <see cref="Component"/> is the declaration's
/// slot <c>0..3</c> (X/Y/Z/W). <see cref="TempoSynced"/> reads <see cref="RateHz"/> as cycles per beat on the
/// transport grid, otherwise the route runs on the render clock. The offset is
/// <c>shape * Depth * (Max - Min) * 0.5</c>, clamped to the declaration range.
/// </para>
/// </summary>
public sealed record Modulator(
    string TargetAddress,
    LfoShape Shape = LfoShape.Sine,
    double RateHz = 0.5,
    float Depth = 0.5f,
    bool TempoSynced = false,
    int Component = 0);
