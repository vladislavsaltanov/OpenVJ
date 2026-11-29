using OpenVJ.Core.Modulation;

namespace OpenVJ.Control.Modulation;

/// <summary>
/// Pure random shapes shared by the frame evaluator and the UI preview. The value is a function of the
/// cycle index and seed alone: no state, no <see cref="Random"/>, and the same inputs give the same output
/// on the render thread and in the inspector.
/// </summary>
public static class RandomShape
{
    /// <summary>[Query] splitmix64 of the cycle index mapped to <c>[0, 1)</c>.</summary>
    public static float Value01(long cycleIndex, int seed)
    {
        ulong z = unchecked((ulong)cycleIndex + ((ulong)(uint)seed * 0x9E3779B97F4A7C15UL));
        z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
        z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
        z ^= z >> 31;

        // Top 53 bits are the mantissa width, so the conversion is exact.
        return (float)((z >> 11) * (1.0 / 9007199254740992.0));
    }

    /// <summary>[Query] Value of <paramref name="mode"/> at <paramref name="phase"/> in <c>[0, 1)</c>.</summary>
    public static double Evaluate(RandomMode mode, double phase, long cycleIndex, int seed) => mode switch
    {
        RandomMode.Smooth => Value01(cycleIndex, seed)
            + (Value01(cycleIndex + 1, seed) - Value01(cycleIndex, seed)) * phase,
        RandomMode.Trigger => Value01(cycleIndex, seed) * (1.0 - phase),
        _ => Value01(cycleIndex, seed),
    };
}
