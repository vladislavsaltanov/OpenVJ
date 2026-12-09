using OpenVJ.Control.Modulation;
using OpenVJ.Core.Modulation;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Ui;

/// <summary>Snapshot of the control node feeding an incoming route: what the UI needs to preview it.</summary>
public sealed record ControlSourceInfo(string InstanceId, string EffectId, IReadOnlyDictionary<string, ParamValue> Params);

/// <summary>
/// Pure route maths shared by the inspector band, marker and scope. Every formula mirrors
/// <c>ControlGraphEvaluator</c>: <c>Window → Curve → Signed × Amount × span [× 0.5 when bipolar] + Offset × span</c>.
/// The periodic previews reuse the same <see cref="Lfo"/> and <see cref="RandomShape"/> functions as the frame path.
/// </summary>
internal static class ModulationMath
{
    private const double MaxCycleCount = 1e15;

    /// <summary>[Query] Reachable parameter offset of one route over its whole source range, in parameter units.</summary>
    internal static (float Min, float Max) DeltaRange(in ControlEdge edge, float declaredMin, float declaredMax)
    {
        float span = declaredMax - declaredMin;
        float scale = ModMap.Scale(edge.Amount, span, edge.Bipolar);
        float offset = edge.Offset * span;
        float lowShaped = ModMap.Apply(edge.Curve, ModMap.Window(0f, edge.RangeMin, edge.RangeMax));
        float highShaped = ModMap.Apply(edge.Curve, ModMap.Window(1f, edge.RangeMin, edge.RangeMax));
        if (edge.Invert)
        {
            lowShaped = 1f - lowShaped;
            highShaped = 1f - highShaped;
        }
        float low = ModMap.Signed(lowShaped, edge.Bipolar) * scale + offset;
        float high = ModMap.Signed(highShaped, edge.Bipolar) * scale + offset;
        return low <= high ? (low, high) : (high, low); // Step/Linear are monotone; be defensive regardless
    }

    /// <summary>[Query] One route's offset for a current source value, in parameter units.</summary>
    internal static float Delta(in ControlEdge edge, float sourceValue, float declaredMin, float declaredMax)
    {
        float span = declaredMax - declaredMin;
        float scale = ModMap.Scale(edge.Amount, span, edge.Bipolar);
        float offset = edge.Offset * span;
        float curved = ModMap.Apply(edge.Curve, ModMap.Window(sourceValue, edge.RangeMin, edge.RangeMax));
        if (edge.Invert)
            curved = 1f - curved;
        return ModMap.Signed(curved, edge.Bipolar) * scale + offset;
    }

    /// <summary>[Query] Inverse of one route's depth/offset for a desired reachable output band.</summary>
    internal static (float Amount, float Offset) InvertBand(double baseValue, double declaredMin, double declaredMax,
        double lo, double hi, bool bipolar, bool negativeAmount = false)
    {
        float span = (float)(declaredMax - declaredMin);
        if (!(span > 0) || !double.IsFinite(lo) || !double.IsFinite(hi))
            return (0f, 0f);

        float low = (float)Math.Clamp(Math.Min(lo, hi), declaredMin, declaredMax);
        float high = (float)Math.Clamp(Math.Max(lo, hi), declaredMin, declaredMax);
        float center = bipolar ? (low + high) * 0.5f : low;
        float offset = Math.Clamp((center - (float)baseValue) / span, -1f, 1f);
        float amount = Math.Clamp((high - low) / span, 0f, 2f);
        if (negativeAmount)
        {
            // A negative depth sweeps downwards: its high bound is the offset, not the low bound.
            amount = -amount;
            if (!bipolar)
                offset = Math.Clamp(((float)high - (float)baseValue) / span, -1f, 1f);
        }
        return (amount, offset);
    }

    /// <summary>
    /// [Query] Union of the reachable parameter values across routes, clamped to the declaration. Empty
    /// routes produce NaN so the slider draws no band.
    /// </summary>
    internal static (double Lo, double Hi) Band(double baseValue, double paramMin, double paramMax,
        IReadOnlyList<(float Min, float Max)> ranges)
    {
        if (ranges.Count == 0)
            return (double.NaN, double.NaN);

        double lo = double.PositiveInfinity;
        double hi = double.NegativeInfinity;
        for (int i = 0; i < ranges.Count; i++)
        {
            lo = Math.Min(lo, baseValue + ranges[i].Min);
            hi = Math.Max(hi, baseValue + ranges[i].Max);
        }

        return (Math.Clamp(lo, paramMin, paramMax), Math.Clamp(hi, paramMin, paramMax));
    }

    /// <summary>
    /// [Query] Analytic preview of a periodic control source in engine convention. False for sources whose
    /// signal can only come from telemetry (audio, MIDI, math, mixer). Rate-modulation and clock inputs are
    /// not previewed: the engine remains authoritative, the scope shows the free-running shape.
    /// </summary>
    internal static bool TryPeriodicValue(ControlSourceInfo source, double timeSeconds, double bpm,
        out double value, out double raw01)
    {
        value = 0;
        raw01 = 0;

        if (string.Equals(source.EffectId, ControlNodeCatalog.SineId, StringComparison.Ordinal))
        {
            LfoShape shape = (LfoShape)Math.Clamp((int)MathF.Round(ReadParam(source, "shape", 0f)), 0, (int)LfoShape.NoiseHold);
            double rateHz = ReadParam(source, "rateHz", 0.5f);
            bool tempoSynced = ReadParam(source, "tempoSynced", 1f) >= 0.5f;
            double phaseOffset = ReadParam(source, "phase", 0f);
            bool bipolar = ReadParam(source, "bipolar", 0f) >= 0.5f;

            double cycles = (tempoSynced ? timeSeconds * bpm / 60.0 : timeSeconds) * rateHz + phaseOffset;
            SplitCycles(cycles, out long cycleIndex, out double phase);
            double evaluated = Lfo.Evaluate(shape, phase, cycleIndex);
            raw01 = (evaluated + 1.0) * 0.5;
            value = bipolar ? evaluated : raw01;
            return true;
        }

        if (string.Equals(source.EffectId, ControlNodeCatalog.RandomId, StringComparison.Ordinal))
        {
            RandomMode mode = (RandomMode)Math.Clamp((int)MathF.Round(ReadParam(source, "mode", 0f)), 0, (int)RandomMode.Trigger);
            double rateHz = ReadParam(source, "rateHz", 1f);
            bool tempoSynced = ReadParam(source, "tempoSynced", 0f) >= 0.5f;
            int seed = (int)MathF.Round(ReadParam(source, "seed", 1f));

            double cycles = (tempoSynced ? timeSeconds * bpm / 60.0 : timeSeconds) * rateHz;
            SplitCycles(cycles, out long cycleIndex, out double phase);
            double sampled = RandomShape.Evaluate(mode, phase, cycleIndex, seed);
            raw01 = sampled;
            value = sampled;
            return true;
        }

        return false;
    }

    /// <summary>[Query] A source parameter with the catalog default as the fallback.</summary>
    internal static float ReadParam(ControlSourceInfo source, string paramId, float fallback)
    {
        if (source.Params.TryGetValue(paramId, out ParamValue stored) && float.IsFinite(stored.X))
            return stored.X;

        if (ControlNodeCatalog.TryGet(source.EffectId, out ControlNodeDescriptor? descriptor))
        {
            for (int i = 0; i < descriptor.Params.Count; i++)
            {
                if (string.Equals(descriptor.Params[i].Id, paramId, StringComparison.Ordinal))
                    return ParamLayout.ToParamValue(descriptor.Params[i].Default).X;
            }
        }

        return fallback;
    }

    private static void SplitCycles(double cycles, out long cycleIndex, out double phase)
    {
        if (!double.IsFinite(cycles))
        {
            cycleIndex = 0;
            phase = 0.0;
            return;
        }

        double bounded = Math.Clamp(cycles, -MaxCycleCount, MaxCycleCount);
        double edge = Math.Floor(bounded);
        cycleIndex = (long)edge;
        phase = bounded - edge;
    }
}
