using OpenVJ.Core.Modulation;

namespace OpenVJ.Control.Modulation;

/// <summary>
/// Pure range/curve/bipolar maths of one modulation route (spec phase-1 modulation v2). Every function is a total
/// function of its arguments: no state, no allocation, and nothing that can throw on the frame path — a route with
/// a nonsensical window or a NaN knob degrades to "no movement" instead of an exception.
/// </summary>
public static class ModMap
{
    /// <summary>
    /// [Query] Maps a normalized source value onto the route's window and clamps it there, so only
    /// <c>[RangeMin, RangeMax]</c> is the swing and the outside is flat. <c>RangeMax &lt;= RangeMin</c> (including a
    /// NaN bound) means "no window": the raw value passes through.
    /// </summary>
    public static float Window(float value, float min, float max)
        => max > min ? Math.Clamp((value - min) / (max - min), 0f, 1f) : value;

    /// <summary>[Query] Applies a remap curve to a <c>0..1</c> value; an unknown curve passes the value through.</summary>
    public static float Apply(ModCurve curve, float value) => curve switch
    {
        ModCurve.Exponential => value * value,
        ModCurve.Logarithmic => MathF.Sqrt(value),
        ModCurve.Square => value < 0.5f ? 0f : 1f,
        ModCurve.SCurve => value * value * (3f - 2f * value),
        _ => value,
    };

    /// <summary>[Query] Bipolar maps <c>0..1</c> onto <c>-1..1</c> around the resolved value; unipolar keeps it above.</summary>
    public static float Signed(float curved, bool bipolar) => bipolar ? curved * 2f - 1f : curved;

    /// <summary>
    /// [Query] The scale folded into a route once at bind time: <c>Depth</c> of the declared span, halved for a
    /// bipolar swing so the full travel stays inside the declaration.
    /// </summary>
    public static float Scale(float depth, float declaredSpan, bool bipolar)
        => depth * declaredSpan * (bipolar ? 0.5f : 1f);
}
