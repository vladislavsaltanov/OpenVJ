using Microsoft.Extensions.Time.Testing;
using OpenVJ.Control.Modulation;
using OpenVJ.Control.Transport;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;
using OpenVJ.Tests.Scene;
using Xunit;

namespace OpenVJ.Tests.Control;

/// <summary>
/// Modulation matrix (spec §7.3): a route is a pure function of the cycle index and phase, so the same timeline
/// renders identically at any frame cadence; depth scales the declared range and the clamp is the layout's.
/// </summary>
public sealed class ModulationTests
{
    private const double Tolerance = 1e-6;

    [Fact]
    public void Sine_TempoSynced_FollowsTheBeatPhase()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.osc", parameters: [BipolarGain()]);
        SceneGraph graph = Graph(effect);
        ModulationMatrix matrix = Matrix(clock, effect, graph, Sine("osc/gain"));
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();

        AssertNear(0.0, Sample(matrix, layout, values, new FrameContext(0, 0.0)));

        time.Advance(TimeSpan.FromMilliseconds(125)); // a quarter beat at 120 BPM
        AssertNear(1.0, Sample(matrix, layout, values, new FrameContext(1, 0.125)));

        time.Advance(TimeSpan.FromMilliseconds(125)); // half a beat
        AssertNear(0.0, Sample(matrix, layout, values, new FrameContext(2, 0.25)));
    }

    [Fact]
    public void TwoFrameCadences_ProduceIdenticalValues()
    {
        FakeTimeProvider time = new();
        using TransportClock slowClock = new(time);
        using TransportClock fastClock = new(time);
        FakeEffect effect = new("fx.osc", parameters: [BipolarGain()]);
        SceneGraph graph = Graph(effect);
        ModulationMatrix slow = Matrix(slowClock, effect, graph, Sine("osc/gain"));
        ModulationMatrix fast = Matrix(fastClock, effect, graph, Sine("osc/gain"));
        ParamLayout layout = new(effect.Params);
        ParamValue[] slowValues = layout.CreateBuffer();
        ParamValue[] fastValues = layout.CreateBuffer();

        List<double> slowSamples = [];
        List<double> fastSamples = [];
        for (int tick = 0; tick <= 8; tick++)
        {
            double seconds = tick * 0.125;
            // The 30 fps deck samples every second tick, the 60 fps deck samples all of them.
            if (tick % 2 == 0)
                slowSamples.Add(Sample(slow, layout, slowValues, new FrameContext(tick / 2, seconds)));
            fastSamples.Add(Sample(fast, layout, fastValues, new FrameContext(tick, seconds)));

            if (tick < 8)
                time.Advance(TimeSpan.FromMilliseconds(125));
        }

        Assert.Equal(5, slowSamples.Count);
        for (int i = 0; i < slowSamples.Count; i++)
            AssertNear(fastSamples[i * 2], slowSamples[i], 1e-12); // a dropped frame cannot shift the phase
    }

    [Fact]
    public void Square_FlipsExactlyAtTheCycleEdge()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.osc", parameters: [BipolarGain()]);
        SceneGraph graph = Graph(effect);
        ModulationMatrix matrix = Matrix(clock, effect, graph,
            new Modulator("osc/gain", LfoShape.Square, RateHz: 1.0, Depth: 1f, TempoSynced: true));
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();

        AssertNear(1.0, Sample(matrix, layout, values, new FrameContext(0, 0.0)));

        time.Advance(TimeSpan.FromMilliseconds(249));
        AssertNear(1.0, Sample(matrix, layout, values, new FrameContext(1, 0.249)));

        time.Advance(TimeSpan.FromMilliseconds(1)); // exactly half a beat: the edge
        AssertNear(-1.0, Sample(matrix, layout, values, new FrameContext(2, 0.25)));
    }

    [Fact]
    public void NoiseHold_RepeatsWithinOneCycle()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.osc", parameters: [BipolarGain()]);
        SceneGraph graph = Graph(effect);
        ModulationMatrix matrix = Matrix(clock, effect, graph,
            new Modulator("osc/gain", LfoShape.NoiseHold, RateHz: 1.0, Depth: 1f, TempoSynced: true));
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();

        double first = Sample(matrix, layout, values, new FrameContext(0, 0.0));

        time.Advance(TimeSpan.FromMilliseconds(150)); // phase 0.3 of the same cycle
        AssertNear(first, Sample(matrix, layout, values, new FrameContext(1, 0.15)));

        time.Advance(TimeSpan.FromMilliseconds(350)); // one beat later: cycle 1 holds a different value
        Assert.NotEqual(first, Sample(matrix, layout, values, new FrameContext(2, 0.5)));
    }

    [Fact]
    public void DepthZero_LeavesTheResolvedValueAlone()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.osc", parameters:
        [
            new EffectParam("gain", ParamType.Float, "Gain", 0.5f, 0f, 1f),
        ]);
        SceneGraph graph = Graph(effect);
        ModulationMatrix matrix = Matrix(clock, effect, graph,
            new Modulator("osc/gain", LfoShape.Sine, RateHz: 1.0, Depth: 0f, TempoSynced: true));
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();

        time.Advance(TimeSpan.FromMilliseconds(125));
        AssertNear(0.5, Sample(matrix, layout, values, new FrameContext(0, 0.125)));
    }

    [Fact]
    public void Values_ClampToTheDeclaredRange()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.osc", parameters:
        [
            new EffectParam("hi", ParamType.Float, "High", 0.9f, 0f, 1f),
            new EffectParam("lo", ParamType.Float, "Low", 0.1f, 0f, 1f),
        ]);
        SceneGraph graph = Graph(effect);
        ModulationMatrix matrix = Matrix(clock, effect, graph, Sine("osc/hi"), Sine("osc/lo"));
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();

        // One quarter of a 120 BPM beat: the sine is at its top, the timeline below continues from here.
        time.Advance(TimeSpan.FromMilliseconds(125));
        FrameContext quarter = new(0, 0.125);
        layout.Resolve(null, in quarter, values);
        matrix.Modulate(0, layout, values, in quarter);
        AssertNear(1.0, values[0].X); // 0.9 + 0.5 pushes past the top of the range
        AssertNear(0.6, values[1].X);

        time.Advance(TimeSpan.FromMilliseconds(250)); // three quarters of a beat
        FrameContext threeQuarters = new(1, 0.375);
        layout.Resolve(null, in threeQuarters, values);
        matrix.Modulate(0, layout, values, in threeQuarters);
        AssertNear(0.4, values[0].X);
        AssertNear(0.0, values[1].X); // 0.1 - 0.5 falls past the bottom
    }

    [Fact]
    public void TempoSynced_RateIsCyclesPerBeat()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.osc", parameters: [BipolarGain()]);
        SceneGraph graph = Graph(effect);
        ModulationMatrix matrix = Matrix(clock, effect, graph,
            new Modulator("osc/gain", LfoShape.Sine, RateHz: 2.0, Depth: 1f, TempoSynced: true));
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();

        time.Advance(TimeSpan.FromMilliseconds(62.5)); // an eighth of a beat: a quarter of the first cycle
        AssertNear(1.0, Sample(matrix, layout, values, new FrameContext(0, 0.0625)));

        time.Advance(TimeSpan.FromMilliseconds(125)); // three eighths: three quarters of it
        AssertNear(-1.0, Sample(matrix, layout, values, new FrameContext(1, 0.1875)));
    }

    [Fact]
    public void UnknownTargetAddresses_AreSkipped()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.osc", parameters: [BipolarGain()]);
        SceneGraph graph = Graph(effect);
        ModulationMatrix matrix = Matrix(clock, effect, graph,
            Sine("osc/gain"),
            new Modulator("ghost/gain", LfoShape.Square, RateHz: 1.0, Depth: 1f, TempoSynced: true),
            new Modulator("osc/missing", LfoShape.Square, RateHz: 1.0, Depth: 1f, TempoSynced: true),
            new Modulator("osc/gain/extra", LfoShape.Square, RateHz: 1.0, Depth: 1f, TempoSynced: true));
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();

        time.Advance(TimeSpan.FromMilliseconds(125));

        // The live route still runs; the three unresolvable ones contribute nothing instead of throwing.
        AssertNear(1.0, Sample(matrix, layout, values, new FrameContext(0, 0.125)));
        Assert.Equal(4, matrix.Source.Count); // the preset writer gets every route back, resolvable or not
    }

    private static EffectParam BipolarGain() => new("gain", ParamType.Float, "Gain", 0f, -1f, 1f);

    private static SceneGraph Graph(FakeEffect effect) => SceneGraph.Create(
        [SceneFixtures.Effect("osc", effect.Id), SceneFixtures.Output("out")],
        [SceneFixtures.Edge("osc", "out")]);

    private static ModulationMatrix Matrix(ITransportClock clock, FakeEffect effect, SceneGraph graph,
        params Modulator[] modulators)
    {
        ModulationMatrix matrix = new(clock);
        matrix.SetModulators(graph, [effect], modulators);
        return matrix;
    }

    private static Modulator Sine(string address)
        => new(address, LfoShape.Sine, RateHz: 1.0, Depth: 1f, TempoSynced: true);

    /// <summary>Resolve a fresh frame into the node then modulates it, returning the first declared value.</summary>
    private static double Sample(ModulationMatrix matrix, ParamLayout layout, ParamValue[] values, FrameContext ctx)
    {
        layout.Resolve(null, in ctx, values);
        matrix.Modulate(0, layout, values, in ctx);
        return values[0].X;
    }

    private static void AssertNear(double expected, double actual, double tolerance = Tolerance)
        => Assert.True(Math.Abs(expected - actual) <= tolerance, $"expected {expected} ± {tolerance}, got {actual}");
}
