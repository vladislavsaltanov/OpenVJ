using Microsoft.Extensions.Time.Testing;
using OpenVJ.Control.Midi;
using OpenVJ.Control.Modulation;
using OpenVJ.Control.Transport;
using OpenVJ.Core.Midi;
using OpenVJ.Core.Modulation;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;
using OpenVJ.Tests.Scene;
using Xunit;

namespace OpenVJ.Tests.Control;

/// <summary>
/// Modulation v2 (spec §7.3 and phase-1 modulation v2): a source is shared and fanned out, a route owns the target
/// knobs, and every kind walks one pipeline — normalize to 0..1, window, curve, polarity, depth of the declared span,
/// clamp by the layout. Values are a pure function of the timeline and the probe input, so the same timeline renders
/// identically at any frame cadence.
/// </summary>
public sealed class ModulationTests
{
    private const double Tolerance = 1e-6;

    [Fact]
    public void OneSource_FeedsTwoRoutes_WithOneResolutionPerFrame()
    {
        FakeTimeProvider time = new();
        using TransportClock inner = new(time);
        CountingClock clock = new(inner);
        FakeEffect effect = new("fx.osc", parameters: [BipolarGain(), BipolarGain("tint")]);
        SceneGraph graph = Graph(effect);
        ModulationMatrix matrix = Matrix(clock, effect, graph, [Lfo("lfo")],
            [Route("lfo", "osc/gain", depth: 1f), Route("lfo", "osc/tint", depth: 0.5f)]);
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();

        time.Advance(TimeSpan.FromMilliseconds(125)); // a quarter beat: the sine is at its top
        FrameContext quarter = new(0, 0.125);
        layout.Resolve(null, in quarter, values);
        matrix.Modulate(0, layout, values, in quarter);

        AssertNear(1.0, values[0].X);  // depth 1 of a -1..1 declaration: the full positive travel
        AssertNear(0.5, values[1].X);  // the same source, half the depth
        Assert.Equal(1, clock.BeatReads); // fan-out costs one source evaluation, not one per route

        time.Advance(TimeSpan.FromMilliseconds(250)); // three quarters of a beat: the sine is at its bottom
        FrameContext threeQuarters = new(1, 0.375);
        layout.Resolve(null, in threeQuarters, values);
        matrix.Modulate(0, layout, values, in threeQuarters);

        AssertNear(-1.0, values[0].X);
        AssertNear(-0.5, values[1].X);
        Assert.Equal(2, clock.BeatReads);
    }

    [Fact]
    public void RangeWindow_MapsOnlyTheWindowAndIsFlatOutside()
    {
        FakeEffect effect = new("fx.osc", parameters: [UnitGain()]);
        SceneGraph graph = Graph(effect);
        using TransportClock clock = new(new FakeTimeProvider());
        FakeInput input = new();
        ModulationMatrix matrix = Matrix(clock, effect, graph, [Midi("cc")],
            [Route("cc", "osc/gain", depth: 1f, bipolar: false, rangeMin: 0.25f, rangeMax: 0.75f)]);
        matrix.Input = input;
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();

        // The middle half of the source covers the whole target span; both ends are flat, never extrapolated.
        int frame = 0;
        double At(float controller)
        {
            input.Controller = controller;
            return Sample(matrix, layout, values, new FrameContext(frame++, 0.0));
        }

        AssertNear(0.0, At(0f));
        AssertNear(0.0, At(0.24f));
        AssertNear(0.0, At(0.25f));
        AssertNear(0.5, At(0.5f));
        AssertNear(1.0, At(0.75f));
        AssertNear(1.0, At(1f));
    }

    [Theory]
    [InlineData(ModCurve.Linear, 0.5)]
    [InlineData(ModCurve.Exponential, 0.25)]
    [InlineData(ModCurve.Logarithmic, 0.7071067811865476)]
    [InlineData(ModCurve.Square, 1.0)]
    [InlineData(ModCurve.SCurve, 0.5)]
    public void Curve_MapsTheMidpoint(ModCurve curve, double expected)
    {
        FakeEffect effect = new("fx.osc", parameters: [UnitGain()]);
        SceneGraph graph = Graph(effect);
        using TransportClock clock = new(new FakeTimeProvider());
        ModulationMatrix matrix = Matrix(clock, effect, graph, [Midi("cc")],
            [Route("cc", "osc/gain", depth: 1f, bipolar: false, curve: curve)]);
        matrix.Input = new FakeInput { Controller = 0.5f };
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();

        AssertNear(expected, Sample(matrix, layout, values, new FrameContext(0, 0.0)), 1e-5);
    }

    [Fact]
    public void AudioThreshold_GatesTheQuietRoomAndRenormalizesAboveIt()
    {
        FakeEffect effect = new("fx.osc", parameters: [Gain(0.2f)]);
        SceneGraph graph = Graph(effect);
        using TransportClock clock = new(new FakeTimeProvider());
        FakeInput input = new();
        ModulationMatrix matrix = Matrix(clock, effect, graph, [Audio("band", threshold: 0.15f)],
            [Route("band", "osc/gain", depth: 1f, bipolar: false)]);
        matrix.Input = input;
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();

        input.Bands = [0.1f]; // a quiet room: below the threshold the base value is left alone
        AssertNear(0.2, Sample(matrix, layout, values, new FrameContext(0, 0.0)));

        // Above the threshold the band is renormalized to its remaining travel: (0.575 - 0.15) / 0.85 = 0.5.
        input.Bands = [0.575f];
        AssertNear(0.7, Sample(matrix, layout, values, new FrameContext(1, 0.0)));
    }

    [Fact]
    public void AudioWithoutInput_ContributesNothing()
    {
        FakeEffect effect = new("fx.osc", parameters: [Gain(0.2f)]);
        SceneGraph graph = Graph(effect);
        using TransportClock clock = new(new FakeTimeProvider());
        ModulationMatrix matrix = Matrix(clock, effect, graph, [Audio("band")],
            [Route("band", "osc/gain", depth: 1f, bipolar: false)]);
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();

        Assert.Single(matrix.Sources);                          // the source is bound…
        AssertNear(0.2, Sample(matrix, layout, values, new FrameContext(0, 0.0))); // …but has no probe to read
    }

    [Fact]
    public void FakeInput_DrivesABandAndAController()
    {
        FakeEffect effect = new("fx.osc", parameters: [UnitGain(), UnitGain("tint")]);
        SceneGraph graph = Graph(effect);
        using TransportClock clock = new(new FakeTimeProvider());
        FakeInput input = new() { Bands = [0.4f], Controller = 0.9f };
        ModulationMatrix matrix = Matrix(clock, effect, graph,
            [Audio("band", threshold: 0f), Midi("cc")],
            [
                Route("band", "osc/gain", depth: 1f, bipolar: false),
                Route("cc", "osc/tint", depth: 1f, bipolar: false),
            ]);
        matrix.Input = input;
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();

        AssertNear(0.4, Sample(matrix, layout, values, new FrameContext(0, 0.0), 0));
        AssertNear(0.9, values[1].X);
    }

    [Fact]
    public void MidiContinuous_MovesTheParameterWithAValueAndStaysPutWithoutInput()
    {
        FakeEffect effect = new("fx.osc", parameters: [Gain(0.2f)]);
        SceneGraph graph = Graph(effect);
        using TransportClock clock = new(new FakeTimeProvider());
        ModulationMatrix matrix = Matrix(clock, effect, graph, [Midi("cc")],
            [Route("cc", "osc/gain", depth: 1f, bipolar: false)]);
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();

        // No probe at all: the MIDI source is bound, but with no input it contributes nothing and the value survives.
        AssertNear(0.2, Sample(matrix, layout, values, new FrameContext(0, 0.0)));

        // A live CC replaces that view: the source's channel 0 is omni, so the wire channel does not matter.
        MidiModulationInput input = new();
        input.Apply([new MidiMessage(0, MidiKind.ControlChange, 4, 74, 64)], 0.0);
        matrix.Input = input;

        AssertNear(0.2 + (64.0 / 127.0), Sample(matrix, layout, values, new FrameContext(1, 0.0)));
    }

    [Fact]
    public void TriggerOnly_EmitsExactlyOnePulseFrame()
    {
        FakeEffect effect = new("fx.osc", parameters: [UnitGain()]);
        SceneGraph graph = Graph(effect);
        using TransportClock clock = new(new FakeTimeProvider());
        FakeInput input = new();
        ModulationMatrix matrix = Matrix(clock, effect, graph,
            [Audio("band", threshold: 0.3f, triggerOnly: true)],
            [Route("band", "osc/gain", depth: 1f, bipolar: false)]);
        matrix.Input = input;
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();

        int frame = 0;
        double At(float band)
        {
            input.Bands = [band];
            return Sample(matrix, layout, values, new FrameContext(frame++, 0.0));
        }

        AssertNear(0.0, At(0f));   // silence
        AssertNear(0.0, At(0.1f)); // still under the threshold
        AssertNear(1.0, At(0.5f)); // the crossing: one full frame
        AssertNear(0.0, At(0.6f)); // still above, but no longer a crossing
        AssertNear(0.0, At(0.1f)); // back down
        AssertNear(1.0, At(0.5f)); // and a new crossing fires again
    }

    [Fact]
    public void RandomHold_IsDeterministicAtAnyFrameCadence()
    {
        FakeTimeProvider time = new();
        using TransportClock slowClock = new(time);
        using TransportClock fastClock = new(time);
        FakeEffect effect = new("fx.osc", parameters: [UnitGain()]);
        SceneGraph graph = Graph(effect);
        ModSource source = RandomSource(RandomMode.Hold);
        ModRoute route = Route("rnd", "osc/gain", depth: 1f, bipolar: false);
        ModulationMatrix slow = Matrix(slowClock, effect, graph, [source], [route]);
        ModulationMatrix fast = Matrix(fastClock, effect, graph, [source], [route]);
        ParamLayout slowLayout = new(effect.Params);
        ParamLayout fastLayout = new(effect.Params);
        ParamValue[] slowValues = slowLayout.CreateBuffer();
        ParamValue[] fastValues = fastLayout.CreateBuffer();

        List<double> slowSamples = [];
        List<double> fastSamples = [];
        for (int tick = 0; tick <= 8; tick++)
        {
            double seconds = tick * 0.125;
            // The 30 fps deck samples every second tick, the 60 fps deck samples all of them.
            if (tick % 2 == 0)
                slowSamples.Add(Sample(slow, slowLayout, slowValues, new FrameContext(tick / 2, seconds)));
            fastSamples.Add(Sample(fast, fastLayout, fastValues, new FrameContext(tick, seconds)));

            if (tick < 8)
                time.Advance(TimeSpan.FromMilliseconds(125));
        }

        Assert.Equal(5, slowSamples.Count);
        for (int i = 0; i < slowSamples.Count; i++)
            Assert.Equal(slowSamples[i], fastSamples[i * 2], 12); // a dropped frame cannot change the value
    }

    [Fact]
    public void RandomSmooth_InterpolatesBetweenTwoCycleHolds()
    {
        FakeTimeProvider time = new();
        using TransportClock holdClock = new(time);
        using TransportClock smoothClock = new(time);
        FakeEffect effect = new("fx.osc", parameters: [UnitGain()]);
        SceneGraph graph = Graph(effect);
        ModSource hold = RandomSource(RandomMode.Hold);
        ModSource smooth = hold with { Random = RandomMode.Smooth };
        ModRoute route = Route("rnd", "osc/gain", depth: 1f, bipolar: false);
        ModulationMatrix holdMatrix = Matrix(holdClock, effect, graph, [hold], [route]);
        ModulationMatrix smoothMatrix = Matrix(smoothClock, effect, graph, [smooth], [route]);
        ParamLayout holdLayout = new(effect.Params);
        ParamLayout smoothLayout = new(effect.Params);
        ParamValue[] holdValues = holdLayout.CreateBuffer();
        ParamValue[] smoothValues = smoothLayout.CreateBuffer();

        double first = Sample(holdMatrix, holdLayout, holdValues, new FrameContext(0, 0.0));

        time.Advance(TimeSpan.FromMilliseconds(250)); // half of the first cycle
        double middle = Sample(smoothMatrix, smoothLayout, smoothValues, new FrameContext(0, 0.25));

        time.Advance(TimeSpan.FromMilliseconds(250)); // the next cycle edge
        double second = Sample(holdMatrix, holdLayout, holdValues, new FrameContext(1, 0.5));

        Assert.NotEqual(first, second);
        AssertNear((first + second) / 2, middle); // smooth is the midpoint of the two holds, hold is not
    }

    [Fact]
    public void BipolarSwingsBothWays_UnipolarOnlyAdds()
    {
        FakeEffect effect = new("fx.osc", parameters: [BipolarGain("bip"), UnitGain("uni")]);
        SceneGraph graph = Graph(effect);
        using TransportClock clock = new(new FakeTimeProvider());
        FakeInput input = new();
        ModulationMatrix matrix = Matrix(clock, effect, graph, [Midi("cc")],
            [
                Route("cc", "osc/bip", depth: 1f, bipolar: true),
                Route("cc", "osc/uni", depth: 1f, bipolar: false),
            ]);
        matrix.Input = input;
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();

        int frame = 0;
        (double Bipolar, double Unipolar) At(float controller)
        {
            input.Controller = controller;
            Sample(matrix, layout, values, new FrameContext(frame++, 0.0));
            return (values[0].X, values[1].X);
        }

        (double lowBipolar, double lowUnipolar) = At(0f);
        AssertNear(-1.0, lowBipolar); // a bipolar route swings below the resolved value…
        AssertNear(0.0, lowUnipolar); // …an unipolar one never does

        (double highBipolar, double highUnipolar) = At(1f);
        AssertNear(1.0, highBipolar);
        AssertNear(1.0, highUnipolar); // +span: the whole positive travel of the 0..1 declaration
    }

    [Fact]
    public void DepthZero_LeavesTheResolvedValueAlone()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.osc", parameters: [Gain(0.5f)]);
        SceneGraph graph = Graph(effect);
        ModulationMatrix matrix = Matrix(clock, effect, graph, [Lfo("lfo")],
            [Route("lfo", "osc/gain", depth: 0f)]);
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
        FakeEffect effect = new("fx.osc", parameters: [Gain(0.9f, "hi"), Gain(0.1f, "lo")]);
        SceneGraph graph = Graph(effect);
        ModulationMatrix matrix = Matrix(clock, effect, graph, [Lfo("lfo")],
            [Route("lfo", "osc/hi"), Route("lfo", "osc/lo")]);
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
    public void UnresolvableRoutes_AreDroppedButStillListed()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.osc", parameters: [BipolarGain()]);
        SceneGraph graph = Graph(effect);
        ModulationMatrix matrix = Matrix(clock, effect, graph, [Lfo("lfo")],
            [
                Route("lfo", "osc/gain"),
                Route("ghost", "osc/gain"),      // no such source in this bank
                Route("lfo", "ghost/gain"),      // no such node
                Route("lfo", "osc/missing"),     // no such param
                Route("lfo", "osc/gain/extra"),  // not an "{instance}/{param}" address
            ]);
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();

        time.Advance(TimeSpan.FromMilliseconds(125));

        // The live route still runs; the four unresolvable ones contribute nothing instead of throwing.
        AssertNear(1.0, Sample(matrix, layout, values, new FrameContext(0, 0.125)));
        Assert.Equal(5, matrix.Routes.Count);  // the preset writer gets every route back, resolvable or not
        Assert.Single(matrix.Sources);
    }

    /// <summary>Sine, one cycle per beat on the transport grid unless a test says otherwise.</summary>
    private static ModSource Lfo(string id) => new(id, ModSourceKind.Lfo, id, RateHz: 1.0, TempoSynced: true);

    /// <summary>Random source on the same grid: at 120 BPM one cycle is one beat.</summary>
    private static ModSource RandomSource(RandomMode mode)
        => new("rnd", ModSourceKind.Random, "Random", RateHz: 1.0, TempoSynced: true, Random: mode, Seed: 7);

    private static ModSource Audio(string id, int band = 0, float threshold = 0.15f, bool triggerOnly = false)
        => new(id, ModSourceKind.Audio, id, Band: band, Threshold: threshold, TriggerOnly: triggerOnly);

    private static ModSource Midi(string id, MidiMode mode = MidiMode.Continuous)
        => new(id, ModSourceKind.Midi, id, MidiController: 74, Midi: mode);

    private static ModRoute Route(string sourceId, string address, float depth = 1f, int component = 0,
        ModCurve curve = ModCurve.Linear, bool bipolar = true, float rangeMin = 0f, float rangeMax = 1f)
        => new(sourceId, address, component, depth, rangeMin, rangeMax, curve, bipolar);

    private static EffectParam BipolarGain(string id = "gain") => new(id, ParamType.Float, "Gain", 0f, -1f, 1f);

    private static EffectParam UnitGain(string id = "gain") => new(id, ParamType.Float, "Gain", 0f, 0f, 1f);

    private static EffectParam Gain(float value, string id = "gain")
        => new(id, ParamType.Float, "Gain", value, 0f, 1f);

    private static SceneGraph Graph(FakeEffect effect) => SceneGraph.Create(
        [SceneFixtures.Effect("osc", effect.Id), SceneFixtures.Output("out")],
        [SceneFixtures.Edge("osc", "out")]);

    private static ModulationMatrix Matrix(ITransportClock clock, FakeEffect effect, SceneGraph graph,
        IReadOnlyList<ModSource> sources, IReadOnlyList<ModRoute> routes)
    {
        ModulationMatrix matrix = new(clock);
        matrix.SetRoutes(graph, [effect], sources, routes);
        return matrix;
    }

    /// <summary>Resolve a fresh frame into the node then modulate it, returning one declared value.</summary>
    private static double Sample(ModulationMatrix matrix, ParamLayout layout, ParamValue[] values, FrameContext ctx,
        int index = 0)
    {
        layout.Resolve(null, in ctx, values);
        matrix.Modulate(0, layout, values, in ctx);
        return values[index].X;
    }

    private static void AssertNear(double expected, double actual, double tolerance = Tolerance)
        => Assert.True(Math.Abs(expected - actual) <= tolerance, $"expected {expected} ± {tolerance}, got {actual}");

    /// <summary>Transport double that counts phase reads, so "one source evaluation per frame" is observable.</summary>
    private sealed class CountingClock(ITransportClock inner) : ITransportClock
    {
        public int BeatReads { get; private set; }

        public TransportSource Source => inner.Source;

        public double Bpm => inner.Bpm;

        public BeatState CurrentBeat
        {
            get
            {
                BeatReads++;
                return inner.CurrentBeat;
            }
        }

        public event Action<BeatEvent>? BeatTriggered
        {
            add => inner.BeatTriggered += value;
            remove => inner.BeatTriggered -= value;
        }

        public BeatState Poll() => inner.Poll();

        public void Tap() => inner.Tap();

        public void SetBpm(double bpm) => inner.SetBpm(bpm);

        public void Start() => inner.Start();
    }

    /// <summary>Probe double: bands, one controller and one trigger channel, each switchable off to model no device.</summary>
    private sealed class FakeInput : IModulationInput
    {
        public float[] Bands { get; set; } = [];

        public bool HasBands { get; set; } = true;

        public float Controller { get; set; }

        public bool HasController { get; set; } = true;

        public float Gate { get; set; }

        public float Velocity { get; set; }

        public bool HasTrigger { get; set; } = true;

        public bool TryGetBands(out ReadOnlySpan<float> bands)
        {
            if (!HasBands)
            {
                bands = default;
                return false;
            }

            bands = Bands;
            return true;
        }

        public bool TryGetController(int channel, int controller, out float value)
        {
            value = Controller;
            return HasController;
        }

        public bool TryGetTrigger(int channel, out float gate, out float velocity)
        {
            gate = Gate;
            velocity = Velocity;
            return HasTrigger;
        }
    }
}
