using OpenVJ.Core.Modulation;

namespace OpenVJ.Control.Modulation;

/// <summary>
/// Pure shape evaluation for one modulation route (spec §7.3). The caller supplies the cycle phase and index, so
/// the value depends on those two numbers alone: no state, no <see cref="Random"/>, and the same inputs give the
/// same output even when the same timeline is rendered twice.
/// </summary>
public static class Lfo
{
    /// <summary>
    /// [Query] Value of <paramref name="shape"/> at <paramref name="cyclePhase"/> (expected in <c>[0, 1)</c>), in
    /// <c>[-1, 1]</c>. <paramref name="cycleIndex"/> only drives <see cref="LfoShape.NoiseHold"/>.
    /// </summary>
    public static double Evaluate(LfoShape shape, double cyclePhase, long cycleIndex) => shape switch
    {
        LfoShape.Sine => Math.Sin(cyclePhase * Math.Tau),
        LfoShape.Triangle => Triangle(cyclePhase),
        LfoShape.Saw => 2.0 * cyclePhase - 1.0,
        LfoShape.Square => cyclePhase < 0.5 ? 1.0 : -1.0,
        LfoShape.NoiseHold => Noise(cycleIndex),
        _ => 0.0, // an unknown shape is silence, never an exception on the frame path
    };

    /// <summary>Trimmed triangle: 0 → +1 → 0 → -1 → 0, so it starts where the sine does.</summary>
    private static double Triangle(double phase)
    {
        if (phase < 0.25)
            return 4.0 * phase;
        if (phase < 0.75)
            return 2.0 - 4.0 * phase;
        return 4.0 * phase - 4.0;
    }

    /// <summary>
    /// splitmix64 of the cycle index mapped to <c>[-1, 1)</c>: a value that is held for a whole cycle and repeats
    /// for the same cycle, which a stateful generator could not promise across a re-render.
    /// </summary>
    private static double Noise(long cycleIndex)
    {
        ulong z = unchecked((ulong)cycleIndex + 0x9E3779B97F4A7C15UL);
        z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
        z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
        z ^= z >> 31;
        // Top 53 bits are the mantissa width, so the conversion to double is exact.
        return (z >> 11) * (2.0 / 9007199254740992.0) - 1.0;
    }
}
