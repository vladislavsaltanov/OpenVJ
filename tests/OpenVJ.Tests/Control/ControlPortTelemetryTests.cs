using Microsoft.Extensions.Time.Testing;
using OpenVJ.Control.Modulation;
using OpenVJ.Control.Transport;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;
using OpenVJ.Tests.Scene;
using Xunit;

namespace OpenVJ.Tests.Control;

/// <summary>
/// The inspector needs the value of every control output port, not just each node's primary output: a
/// route from <c>audio_react.envelope</c> or <c>audio_in.level</c> must see its own signal.
/// </summary>
public sealed class ControlPortTelemetryTests
{
    [Fact]
    public void SnapshotPortOutputs_CoversEveryPortOfEveryControlNode()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("amount", ParamType.Float, "Amount", 0f, 0f, 1f)]);
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_in", NodeKind.ControlSource, ControlNodeCatalog.AudioInId, true,
                    new Dictionary<string, ParamValue> { ["gain"] = 1f, ["smooth"] = 0f }),
                new SceneNode("c_react", NodeKind.ControlProcessor, ControlNodeCatalog.AudioReactId, true,
                    new Dictionary<string, ParamValue>
                    {
                        ["band"] = 2f,
                        ["threshold"] = 0.2f,
                        ["attackMs"] = 1f,
                        ["releaseMs"] = 50f,
                    }),
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.a"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")],
            [
                new ControlEdge("c_in", "spectrum", "c_react", "spectrum", Amount: 1f, Bipolar: false),
                new ControlEdge("c_react", "envelope", "e", "amount", Amount: 1f, Bipolar: false),
            ]);

        ControlGraphEvaluator evaluator = new(clock);
        evaluator.Input = new FakeProbe { Bands = [0f, 0f, 0.4f, 0.4f, 0.4f] };
        evaluator.Compile(graph, [effect]);

        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        FrameContext ctx = new(1, 0.25);
        layout.Resolve(null, in ctx, values);
        evaluator.ModulateVideoNode(3, layout, values, in ctx);

        Dictionary<string, float> ports = new();
        evaluator.SnapshotPortOutputs(ports);

        Assert.True(ports.ContainsKey("c_in/spectrum"));
        Assert.True(ports.ContainsKey("c_in/level"));
        Assert.True(ports.ContainsKey("c_react/envelope"));
        Assert.True(ports.ContainsKey("c_react/trigger"));
        Assert.True(ports.ContainsKey("c_react/level"));
        Assert.True(ports.ContainsKey("c_react/gate"));
        Assert.InRange(ports["c_react/envelope"], 0f, 1f);
        Assert.Equal(6, ports.Count);

        // Precomputed port keys keep repeated UI telemetry snapshots allocation-free.
        evaluator.Evaluate(new FrameContext(2, 0.3));
        Dictionary<string, float> warm = new(16, StringComparer.Ordinal);
        evaluator.SnapshotPortOutputs(warm);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 20; i++)
            evaluator.SnapshotPortOutputs(warm);
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, allocAfter - allocBefore);
    }
}
