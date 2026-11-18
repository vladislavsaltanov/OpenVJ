namespace OpenVJ.Core.Modulation;

/// <summary>How a <see cref="ModSourceKind.Random"/> source reads its hash (spec phase-1 modulation v2).</summary>
public enum RandomMode
{
    /// <summary>One value per cycle, held until the next edge; resamples on the transport grid.</summary>
    Hold,

    /// <summary>Linear interpolation between two neighbouring cycle values, so the move is continuous.</summary>
    Smooth,

    /// <summary>One-shot envelope: jumps to the cycle value at the edge, decays to zero across the cycle.</summary>
    Trigger,
}
