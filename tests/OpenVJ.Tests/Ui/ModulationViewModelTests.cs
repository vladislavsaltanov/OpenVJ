using OpenVJ.Core.Modulation;
using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Ui;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Ui;

/// <summary>
/// Inspector wiring: a route's reachable band, live marker and scope history, including mute, telemetry
/// silence and multiple cables on one parameter.
/// </summary>
public sealed class ModulationViewModelTests
{
    [Fact]
    public void SineRouteBuildsTheBandAndMovesTheMarker()
    {
        ParamViewModel param = Param(0.5f, SineEdge("value", amount: 0.5f), SineSource(rateHz: 1f));

        param.Tick(0.25, 120, null);

        Assert.True(param.HasModulation);
        Assert.Equal(0.5, param.BandLo, 3);
        Assert.Equal(1.0, param.BandHi, 3);
        Assert.Equal(1.0, param.LiveValue, 3); // sine peak at a quarter period
        Assert.False(param.HasClip);
    }

    [Fact]
    public void TelemetryRouteUsesThePortLevel()
    {
        ParamViewModel param = Param(0.5f, TelemetryEdge("envelope", amount: 0.5f), AudioSource());

        param.Tick(0, 120, new Dictionary<string, float> { ["c_aud/envelope"] = 0.5f });

        Assert.Equal(0.75, param.LiveValue, 3);
        Assert.Equal(0.5, param.BandLo, 3);
        Assert.Equal(1.0, param.BandHi, 3);
    }

    [Fact]
    public void MissingTelemetryParksTheMarkerAtTheBase()
    {
        ParamViewModel param = Param(0.5f, TelemetryEdge("envelope", amount: 0.5f), AudioSource());

        param.Tick(0, 120, null);

        Assert.Equal(0.5, param.LiveValue, 3);
        Assert.False(double.IsNaN(param.BandLo));
    }

    [Fact]
    public void BypassedRouteRemovesTheBandAndTheScope()
    {
        ParamViewModel param = Param(0.5f, SineEdge("value", amount: 0.5f), SineSource(rateHz: 1f));

        param.IncomingRoutes[0].Bypass = true;
        param.Tick(0.25, 120, null);

        Assert.True(double.IsNaN(param.BandLo));
        Assert.True(double.IsNaN(param.LiveValue));
        Assert.Null(param.IncomingRoutes[0].RoutedSamples);
    }

    [Fact]
    public void TwoRoutesUnionOnlyTheActiveOne()
    {
        ParamViewModel param = Param(0.5f,
            SineEdge("value", amount: 0.5f),
            SineSource(rateHz: 1f),
            TelemetryEdge("envelope", amount: 2f),
            AudioSource());

        param.IncomingRoutes[1].Bypass = true;
        param.Tick(0.25, 120, new Dictionary<string, float> { ["c_aud/envelope"] = 1f });

        // Only the sine route remains: 0.5 .. 1.0, not the audio route's 0.5 .. 2 (clamped).
        Assert.Equal(0.5, param.BandLo, 3);
        Assert.Equal(1.0, param.BandHi, 3);
    }

    [Fact]
    public void ClosedWindowStaysPassThrough()
    {
        ParamViewModel param = Param(0.5f, SineEdge("value", amount: 0.5f, rangeMin: 0.5f, rangeMax: 0.5f), SineSource(rateHz: 1f));

        param.Tick(0.25, 120, null);

        Assert.Equal(0.5, param.BandLo, 3);
        Assert.Equal(1.0, param.BandHi, 3);
    }

    [Fact]
    public void EditingAmountRecomputesTheBand()
    {
        ParamViewModel param = Param(0.5f, SineEdge("value", amount: 0.5f), SineSource(rateHz: 1f));
        param.Tick(0.25, 120, null);

        param.IncomingRoutes[0].Amount = 0.2;
        param.Tick(0.25, 120, null);

        Assert.Equal(0.7, param.BandHi, 3);
    }

    [Fact]
    public void DraggingBandHighUpdatesStrengthAndBand()
    {
        ParamViewModel param = Param(0.5f, SineEdge("value", amount: 0.5f), SineSource(1f));

        param.BandEdgeChangedCommand.Execute(new ParamSlider.BandEdgeChange(false, 0.8));

        Assert.Equal(0.3, param.IncomingRoutes[0].Amount, 3);
        Assert.Equal(0.0, param.IncomingRoutes[0].Offset, 3);
        param.Tick(0.25, 120, null);
        Assert.Equal(0.8, param.BandHi, 3);
    }

    [Fact]
    public void DraggingBandLowOnBipolarKeepsCentre()
    {
        ParamViewModel param = Param(0.5f, SineEdge("value", amount: 0.5f), SineSource(1f));
        param.IncomingRoutes[0].Bipolar = true;
        param.Tick(0.25, 120, null);

        param.BandEdgeChangedCommand.Execute(new ParamSlider.BandEdgeChange(true, 0.25));

        Assert.Equal(0.5, param.IncomingRoutes[0].Amount, 3);
        Assert.Equal(0f, param.IncomingRoutes[0].Offset, 3);
    }

    [Fact]
    public void DraggingBandEdgeEditsOnlyTheSelectedRoute()
    {
        ParamViewModel param = Param(0.5f,
            SineEdge("value", amount: 0.5f), SineSource(1f),
            TelemetryEdge("envelope", amount: 0.5f), AudioSource());
        param.IncomingRoutes[1].IsSelected = true;

        param.BandEdgeChangedCommand.Execute(new ParamSlider.BandEdgeChange(false, 0.8));

        Assert.Equal(0.5, param.IncomingRoutes[0].Amount, 3);
        Assert.Equal(0.3, param.IncomingRoutes[1].Amount, 3);
    }

    [Fact]
    public void ReselectingAlreadySelectedRouteEditsIt()
    {
        ParamViewModel param = Param(0.5f,
            SineEdge("value", amount: 0.5f), SineSource(1f),
            TelemetryEdge("envelope", amount: 0.5f), AudioSource());
        param.IncomingRoutes[1].IsSelected = true;
        param.IncomingRoutes[0].Amount = 0.4;

        param.BandEdgeChangedCommand.Execute(new ParamSlider.BandEdgeChange(false, 0.8));

        Assert.Equal(0.3, param.IncomingRoutes[0].Amount, 3);
        Assert.Equal(0.5, param.IncomingRoutes[1].Amount, 3);
    }

    [Fact]
    public void BandDragSeedsTheSelectedRoutesOwnLowBound()
    {
        ParamViewModel param = Param(0.5f,
            SineEdge("value", amount: 0.2f) with { Offset = -0.4f }, SineSource(1f),
            TelemetryEdge("envelope", amount: 0.1f) with { Offset = 0.1f }, AudioSource());
        param.IncomingRoutes[1].IsSelected = true;

        param.BandEdgeChangedCommand.Execute(new ParamSlider.BandEdgeChange(false, 0.9));

        Assert.Equal(0.3, param.IncomingRoutes[1].Amount, 3);
        Assert.Equal(0.1, param.IncomingRoutes[1].Offset, 3); // own low 0.6, not the union low 0.1
    }

    [Fact]
    public void DeletedSelectedRouteIsNotEditedByBandDrag()
    {
        List<ControlEdge> changed = new();
        EffectParam declaration = new("amount", ParamType.Float, "Amount", 0.5f, 0f, 1f, 0.01f);
        ParamViewModel param = ParamViewModel.Create(0, 0, declaration,
            new Dictionary<string, ParamValue> { ["amount"] = 0.5f },
            _ => { },
            incomingControlEdges: [SineEdge("value", amount: 0.5f), TelemetryEdge("envelope", amount: 0.5f)],
            resolveNodeTitle: id => id,
            onControlEdgeChanged: changed.Add,
            onControlEdgeDeleted: _ => { },
            sources: new Dictionary<string, ControlSourceInfo>
            {
                ["c_sin"] = SineSource(1f),
                ["c_aud"] = AudioSource(),
            });
        ControlEdgeRouteViewModel first = param.IncomingRoutes[0];
        first.IsSelected = true;
        param.IncomingRoutes.Remove(first);

        param.BandEdgeChangedCommand.Execute(new ParamSlider.BandEdgeChange(false, 0.8));

        Assert.Equal(0.3, param.IncomingRoutes[0].Amount, 3);
        Assert.DoesNotContain(changed, edge => edge.FromInstanceId == "c_sin");
    }

    [Fact]
    public void IncreasingStrengthClampsTheRouteIntoTheDeclaration()
    {
        ParamViewModel param = Param(0.5f, SineEdge("value", amount: 0.5f) with { Offset = -0.8f }, SineSource(1f));
        param.Tick(0, 120, null);
        Assert.Equal(0.2, param.BandHi, 3);

        param.IncomingRoutes[0].Amount = 1.0;

        Assert.Equal(0.7, param.IncomingRoutes[0].Amount, 3);
        Assert.Equal(-0.5, param.IncomingRoutes[0].Offset, 3);
        param.Tick(0, 120, null);
        Assert.Equal(0.0, param.BandLo, 3);
        Assert.Equal(0.7, param.BandHi, 3);
    }

    [Fact]
    public void DraggingBandHighKeepsNegativeAmountDirection()
    {
        ParamViewModel param = Param(0.5f, SineEdge("value", amount: -0.5f), SineSource(1f));
        param.Tick(0.25, 120, null);

        param.BandEdgeChangedCommand.Execute(new ParamSlider.BandEdgeChange(false, 0.7));

        Assert.Equal(-0.7, param.IncomingRoutes[0].Amount, 3);
        Assert.Equal(0.2, param.IncomingRoutes[0].Offset, 3);
        param.Tick(0.25, 120, null);
        Assert.Equal(0.7, param.BandHi, 3);
        Assert.Equal(0.0, param.BandLo, 3);
    }

    [Fact]
    public void WindowHandlesNeverCross()
    {
        ParamViewModel param = Param(0.5f, SineEdge("value", amount: 0.5f), SineSource(rateHz: 1f));
        ControlEdgeRouteViewModel route = param.IncomingRoutes[0];

        route.RangeMax = 0.2;
        Assert.Equal(0.0, route.RangeMin, 3);
        Assert.Equal(0.2, route.RangeMax, 3);

        route.RangeMin = 0.8; // carries the other handle instead of inverting the pair
        Assert.Equal(0.8, route.RangeMin, 3);
        Assert.Equal(0.8, route.RangeMax, 3);
        Assert.Equal("весь сигнал", route.WindowText);
    }

    [Fact]
    public void InvertedPresetWindowReadsAsWholeSignal()
    {
        ParamViewModel param = Param(0.5f,
            SineEdge("value", amount: 0.5f, rangeMin: 0.6f, rangeMax: 0.1f),
            SineSource(rateHz: 1f));

        Assert.Equal("весь сигнал", param.IncomingRoutes[0].WindowText);
    }

    [Fact]
    public void RoutePastTheTopClips()
    {
        ParamViewModel param = Param(0.9f, SineEdge("value", amount: 0.5f), SineSource(rateHz: 1f));

        param.Tick(0.25, 120, null);

        Assert.Equal(1.0, param.BandHi, 3);
        Assert.True(param.HasClip);
    }

    [Fact]
    public void ScopeHistoryCarriesBothTraces()
    {
        ParamViewModel param = Param(0.5f, SineEdge("value", amount: 0.5f), SineSource(rateHz: 1f));

        for (int i = 0; i < 5; i++)
            param.Tick(i * 0.1, 120, null);

        ControlEdgeRouteViewModel route = param.IncomingRoutes[0];
        Assert.NotNull(route.RoutedSamples);
        Assert.NotNull(route.RawSamples);
        Assert.Equal(5, route.RoutedSamples!.Count);
        Assert.Equal(5, route.RawSamples!.Count);
        Assert.All(route.RoutedSamples, value => Assert.InRange(value, 0f, 1f));
    }

    [Fact]
    public void DirectEdgeInspectionKeepsTheScopeWithoutABand()
    {
        ControlEdge edge = SineEdge("value", amount: 0.5f);
        NodeParamsViewModel vm = NodeParamsViewModel.ForControlEdge(edge, "src", "dst",
            close: () => { }, onChanged: _ => { }, onDeleted: _ => { }, source: SineSource(rateHz: 1f));

        vm.Tick(0.25, 120);

        Assert.Single(vm.DirectEdges);
        Assert.NotNull(vm.DirectEdges[0].RoutedSamples);
        Assert.False(vm.DirectEdges[0].HasTargetSpan);
    }

    private static ParamViewModel Param(float baseValue, params object[] routes)
    {
        List<ControlEdge> edges = new();
        Dictionary<string, ControlSourceInfo> sources = new(StringComparer.Ordinal);
        for (int i = 0; i < routes.Length; i += 2)
        {
            ControlEdge edge = (ControlEdge)routes[i];
            ControlSourceInfo source = (ControlSourceInfo)routes[i + 1];
            edges.Add(edge);
            sources[source.InstanceId] = source;
        }

        EffectParam declaration = new("amount", ParamType.Float, "Amount", baseValue, 0f, 1f, 0.01f);
        return ParamViewModel.Create(0, 0, declaration,
            new Dictionary<string, ParamValue> { ["amount"] = baseValue },
            _ => { },
            incomingControlEdges: edges,
            resolveNodeTitle: id => id,
            onControlEdgeChanged: _ => { },
            onControlEdgeDeleted: _ => { },
            sources: sources);
    }

    private static ControlEdge SineEdge(string port, float amount, float rangeMin = 0f, float rangeMax = 1f)
        => new("c_sin", port, "e", "amount", Amount: amount, Bipolar: false, RangeMin: rangeMin, RangeMax: rangeMax);

    private static ControlEdge TelemetryEdge(string port, float amount)
        => new("c_aud", port, "e", "amount", Amount: amount, Bipolar: false);

    private static ControlSourceInfo SineSource(float rateHz)
        => new("c_sin", ControlNodeCatalog.SineId, new Dictionary<string, ParamValue>
        {
            ["shape"] = 0f,
            ["rateHz"] = rateHz,
            ["tempoSynced"] = 0f,
            ["phase"] = 0f,
            ["bipolar"] = 0f,
        });

    private static ControlSourceInfo AudioSource()
        => new("c_aud", ControlNodeCatalog.AudioReactId, SceneNode.EmptyParams);
}
