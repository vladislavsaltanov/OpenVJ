using OpenVJ.Core.Modulation;
using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Ui;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Ui;

/// <summary>
/// The inspector band and marker must use exactly the engine's route pipeline; these tests pin the
/// range maths against the same formulas <c>ControlGraphEvaluator</c> applies on the frame path.
/// </summary>
public sealed class ModulationMathTests
{
    [Fact]
    public void UnipolarRouteSpansZeroToAmountTimesTheDeclaration()
    {
        ControlEdge edge = Edge(amount: 0.5f, bipolar: false);

        (float min, float max) = ModulationMath.DeltaRange(edge, 0f, 1f);

        Assert.Equal(0f, min, 5);
        Assert.Equal(0.5f, max, 5);
        Assert.Equal(0.25f, ModulationMath.Delta(edge, 0.5f, 0f, 1f), 5);
    }

    [Fact]
    public void BipolarRouteSwingsAroundTheBaseInsideTheDeclaration()
    {
        ControlEdge edge = Edge(amount: 0.5f, bipolar: true);

        (float min, float max) = ModulationMath.DeltaRange(edge, -1f, 1f);

        // Span 2 × Amount 0.5 × bipolar half = ±0.5: the full travel reaches the declaration ends.
        Assert.Equal(-0.5f, min, 5);
        Assert.Equal(0.5f, max, 5);
    }

    [Fact]
    public void OffsetShiftsTheWholeRangeByItsShareOfTheDeclaration()
    {
        ControlEdge edge = Edge(amount: 0.5f, bipolar: false) with { Offset = 0.1f };

        (float min, float max) = ModulationMath.DeltaRange(edge, 0f, 1f);

        Assert.Equal(0.1f, min, 5);
        Assert.Equal(0.6f, max, 5);
    }

    [Fact]
    public void RouteOnALargerDeclarationScalesWithItsSpan()
    {
        (float min, float max) = ModulationMath.DeltaRange(Edge(0.5f, bipolar: false), -2f, 2f);

        Assert.Equal(0f, min, 5);
        Assert.Equal(2f, max, 5);
    }

    [Fact]
    public void ClosedWindowIsAPassThroughLikeTheEngine()
    {
        // ModMap.Window returns the raw value when max <= min; it is "no window", not "no movement".
        ControlEdge edge = Edge(amount: 0.5f, bipolar: false) with { RangeMin = 0.5f, RangeMax = 0.5f };

        (float min, float max) = ModulationMath.DeltaRange(edge, 0f, 1f);

        Assert.Equal(0f, min, 5);
        Assert.Equal(0.5f, max, 5);
    }

    [Fact]
    public void BandUnionsRoutesAndClampsToTheParameter()
    {
        (double lo, double hi) = ModulationMath.Band(0.9, 0, 1, [(0f, 0.5f), (0.2f, 0.8f)]);

        Assert.Equal(0.9, lo, 5);
        Assert.Equal(1.0, hi, 5);
    }

    [Fact]
    public void EmptyBandIsNaN()
    {
        (double lo, double hi) = ModulationMath.Band(0.5, 0, 1, []);

        Assert.True(double.IsNaN(lo));
        Assert.True(double.IsNaN(hi));
    }

    [Fact]
    public void InvertBand_UnipolarRoundTrips()
    {
        (float amount, float offset) = ModulationMath.InvertBand(0.5f, 0f, 1f, 0.5, 1.0, false);

        Assert.Equal(0.5f, amount, 4);
        Assert.Equal(0f, offset, 4);
        ControlEdge edge = Edge(amount, bipolar: false) with { Offset = offset };
        Assert.Equal((0f, 0.5f), ModulationMath.DeltaRange(edge, 0f, 1f));
    }

    [Fact]
    public void InvertBand_BipolarKeepsCentre()
    {
        (float amount, float offset) = ModulationMath.InvertBand(0.5f, 0f, 1f, 0.25, 0.75, true);

        Assert.Equal(0.5f, amount, 4);
        Assert.Equal(0f, offset, 4);
    }

    [Fact]
    public void InvertBand_ClampsToDeclaration()
    {
        (float amount, float offset) = ModulationMath.InvertBand(0.9f, 0f, 1f, 1.4, 1.8, false);

        Assert.Equal(0f, amount, 4);
        Assert.Equal(0.1f, offset, 4);
    }

    [Fact]
    public void SineSourceAdvancesAtItsRateAndRespectsPhase()
    {
        ControlSourceInfo source = Sine(rateHz: 1f, phase: 0f, tempoSynced: false, bipolar: false);

        Assert.True(ModulationMath.TryPeriodicValue(source, 0.25, 120, out double value, out double raw));
        Assert.Equal(1.0, raw, 3);
        Assert.Equal(1.0, value, 3);

        ControlSourceInfo shifted = Sine(rateHz: 1f, phase: 0.5f, tempoSynced: false, bipolar: false);
        Assert.True(ModulationMath.TryPeriodicValue(shifted, 0.25, 120, out _, out double shiftedRaw));
        Assert.Equal(0.0, shiftedRaw, 3); // half a cycle later: the trough
    }

    [Fact]
    public void TempoSyncFollowsTheBpm()
    {
        ControlSourceInfo source = Sine(rateHz: 1f, phase: 0f, tempoSynced: true, bipolar: false);

        Assert.True(ModulationMath.TryPeriodicValue(source, 0.25, 60, out _, out double slow));
        Assert.True(ModulationMath.TryPeriodicValue(source, 0.25, 120, out _, out double fast));

        Assert.Equal(1.0, slow, 3);  // 0.25 cycles at 60 BPM -> sine peak
        Assert.Equal(0.5, fast, 3);  // 0.5 cycles at 120 BPM -> zero crossing
    }

    [Fact]
    public void SineSourceWithoutParamsUsesTheCatalogDefaults()
    {
        ControlSourceInfo source = new("c", ControlNodeCatalog.SineId, SceneNode.EmptyParams);

        Assert.True(ModulationMath.TryPeriodicValue(source, 0.5, 120, out _, out double raw));

        // Defaults: Sync BPM on, 0.5 Hz; at 120 BPM t=0.5 s is one beat = half a cycle -> zero crossing.
        Assert.Equal(0.5, raw, 3);
    }

    [Fact]
    public void NonPeriodicSourcesFallBackToTelemetry()
    {
        ControlSourceInfo source = new("c", ControlNodeCatalog.AudioReactId, SceneNode.EmptyParams);

        Assert.False(ModulationMath.TryPeriodicValue(source, 1.0, 120, out _, out _));
    }

    [Fact]
    public void InvertFlag_MirrorsDeltaAndPreservesDeltaRange()
    {
        ControlEdge edge = Edge(1f, bipolar: false) with { Invert = true };

        Assert.Equal(0.75f, ModulationMath.Delta(edge, 0.25f, 0f, 1f), 4);
        Assert.Equal((0f, 1f), ModulationMath.DeltaRange(edge, 0f, 1f));
    }

    private static ControlEdge Edge(float amount, bool bipolar)
        => new("src", "value", "dst", "amount", Amount: amount, Bipolar: bipolar);

    private static ControlSourceInfo Sine(float rateHz, float phase, bool tempoSynced, bool bipolar)
        => new("c", ControlNodeCatalog.SineId, new Dictionary<string, ParamValue>
        {
            ["shape"] = 0f,
            ["rateHz"] = rateHz,
            ["tempoSynced"] = tempoSynced ? 1f : 0f,
            ["phase"] = phase,
            ["bipolar"] = bipolar ? 1f : 0f,
        });
}
