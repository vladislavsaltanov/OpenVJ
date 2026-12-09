using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Ui;
using Xunit;

namespace OpenVJ.Tests.Ui;

/// <summary>
/// Canvas graph surgery: every gesture either lands as a new validated graph or hands back the previous one.
/// The identity assertions carry the same weight as the wiring ones — the canvas repaints on a changed
/// instance, so a no-op drop or click must return the very graph it was given.
/// </summary>
public sealed class SceneEditTests
{
    // camera -> effect -> output: the smallest scene that can still be edited in both directions.
    private static SceneGraph Chain()
        => SceneGraph.Create(
            [Node("n_src", NodeKind.Source), Node("n_eff", NodeKind.Effect), Node("n_out", NodeKind.Output)],
            [new SceneEdge("n_src", "n_eff", 0), new SceneEdge("n_eff", "n_out", 0)]);

    // Two sources into merge ports 0 and 1, merge into the output.
    private static SceneGraph Merged()
        => SceneGraph.Create(
            [
                Node("n_src1", NodeKind.Source),
                Node("n_src2", NodeKind.Source),
                Node("n_merge", NodeKind.Merge),
                Node("n_out", NodeKind.Output),
            ],
            [
                new SceneEdge("n_src1", "n_merge", 0),
                new SceneEdge("n_src2", "n_merge", 1),
                new SceneEdge("n_merge", "n_out", 0),
            ]);

    private static SceneNode Node(string instanceId, NodeKind kind, CanvasPosition? position = null)
        => new(instanceId, kind, EffectIdOf(kind), Enabled: true, SceneNode.EmptyParams, position);

    private static string EffectIdOf(NodeKind kind) => kind switch
    {
        NodeKind.Source => "src.camera.1",
        NodeKind.Merge => "core.merge",
        NodeKind.Output => "core.output",
        _ => "fx.rgb_shift",
    };

    private static SceneEdge Cable(SceneGraph graph, string toId, int toPort)
        => graph.Edges.Single(edge => edge.ToPort == toPort
            && string.Equals(edge.ToInstanceId, toId, StringComparison.Ordinal));

    [Fact]
    public void Connect_ReplacesTheCableOnTheSameMergePort()
    {
        SceneGraph graph = Merged();

        SceneGraph updated = SceneEdit.Connect(graph, "n_src2", "n_merge", 0);

        // Port 0 now reads the second source; the first source lost its cable and no port carries two.
        Assert.Equal("n_src2", Cable(updated, "n_merge", 0).FromInstanceId);
        Assert.Equal(3, updated.Edges.Count);
        Assert.DoesNotContain(updated.Edges, edge => edge.FromInstanceId == "n_src1");
        Assert.Equal("n_src2", Cable(updated, "n_merge", 1).FromInstanceId);
        Assert.Equal("n_merge", Cable(updated, "n_out", 0).FromInstanceId);
        Assert.Equal(4, updated.Nodes.Count);
    }

    [Fact]
    public void Connect_Twice_ReturnsTheSameGraphInstance()
    {
        SceneGraph once = SceneEdit.Connect(Merged(), "n_src2", "n_merge", 0);

        Assert.Same(once, SceneEdit.Connect(once, "n_src2", "n_merge", 0));
    }

    [Fact]
    public void Connect_ThatClosesACycle_Throws()
    {
        SceneGraph graph = Chain();

        // output -> effect folds the chain onto itself: the validator names the loop and the edit dies.
        SceneValidationException rejected = Assert.Throws<SceneValidationException>(
            () => SceneEdit.Connect(graph, "n_out", "n_eff", 0));

        Assert.Contains("n_eff", rejected.CyclePath);
        Assert.Contains("n_out", rejected.CyclePath);
        Assert.DoesNotContain("n_src", rejected.CyclePath);
        Assert.Equal(2, graph.Edges.Count); // the rejected edit never touched the graph it was given
    }

    [Fact]
    public void Disconnect_RemovesOnlyTheNamedCable()
    {
        SceneGraph updated = SceneEdit.Disconnect(Merged(), "n_src1", "n_merge", 0);

        Assert.Equal(2, updated.Edges.Count);
        Assert.DoesNotContain(updated.Edges, edge => edge.FromInstanceId == "n_src1");
        Assert.Equal("n_src2", Cable(updated, "n_merge", 1).FromInstanceId);
        Assert.Equal("n_merge", Cable(updated, "n_out", 0).FromInstanceId);

        // Right producer, wrong port: that cable is not drawn, so nothing is cut.
        Assert.Same(updated, SceneEdit.Disconnect(updated, "n_src2", "n_merge", 0));
    }

    [Fact]
    public void InsertBeforeOutput_WithoutOutput_KeepsControlEdges()
    {
        SceneNode sine = new("c_sin", NodeKind.ControlSource, ControlNodeCatalog.SineId, true, SceneNode.EmptyParams);
        ControlEdge cable = new("c_sin", "value", "n_eff", "amount", Amount: 1f, Bipolar: false);
        SceneGraph graph = SceneGraph.Create(
            [Node("n_src", NodeKind.Source), Node("n_eff", NodeKind.Effect), sine],
            [new SceneEdge("n_src", "n_eff", 0)],
            [cable]);

        SceneGraph updated = SceneEdit.InsertBeforeOutput(graph, Node("n_add", NodeKind.Effect));

        Assert.Equal(4, updated.Nodes.Count);
        Assert.Equal(cable, Assert.Single(updated.ControlEdges));
    }

    [Fact]
    public void InsertOnEdge_SplitsACableAndKeepsTheConsumerPort()
    {
        SceneGraph graph = Merged();
        SceneNode inserted = Node("n_add", NodeKind.Effect);

        SceneGraph updated = SceneEdit.InsertOnEdge(graph, "n_src2", "n_merge", 1, inserted);

        Assert.Equal(5, updated.Nodes.Count);
        Assert.Equal(4, updated.Edges.Count); // one cable cut, two cables drawn
        Assert.Equal("n_src2", Cable(updated, "n_add", 0).FromInstanceId);
        Assert.Equal("n_add", Cable(updated, "n_merge", 1).FromInstanceId); // the consumer keeps its port number
        Assert.DoesNotContain(
            updated.Edges,
            edge => edge.FromInstanceId == "n_src2" && edge.ToInstanceId == "n_merge");
        Assert.Equal("n_src1", Cable(updated, "n_merge", 0).FromInstanceId); // the sibling port is untouched
    }

    [Fact]
    public void InsertOnEdge_OnAnUnwiredPort_StillInserts()
    {
        SceneGraph graph = SceneGraph.Create(
            [
                Node("n_src", NodeKind.Source),
                Node("n_lonely", NodeKind.Source),
                Node("n_merge", NodeKind.Merge),
                Node("n_out", NodeKind.Output),
            ],
            [new SceneEdge("n_src", "n_merge", 0), new SceneEdge("n_merge", "n_out", 0)]);
        SceneNode inserted = Node("n_add", NodeKind.Effect);

        // Dropped on a merge input that carries no cable: the node lands on that port between the endpoints.
        SceneGraph updated = SceneEdit.InsertOnEdge(graph, "n_lonely", "n_merge", 2, inserted);

        Assert.Equal(5, updated.Nodes.Count);
        Assert.Equal(4, updated.Edges.Count);
        Assert.Equal("n_lonely", Cable(updated, "n_add", 0).FromInstanceId);
        Assert.Equal("n_add", Cable(updated, "n_merge", 2).FromInstanceId);
        Assert.Equal("n_src", Cable(updated, "n_merge", 0).FromInstanceId);
    }

    [Fact]
    public void RemoveNode_DropsItsCablesAndKeepsTheRest()
    {
        SceneGraph updated = SceneEdit.RemoveNode(Merged(), "n_src1");

        Assert.Equal(3, updated.Nodes.Count);
        Assert.DoesNotContain(updated.Nodes, node => node.InstanceId == "n_src1");
        Assert.Equal(2, updated.Edges.Count);
        Assert.Equal("n_merge", Cable(updated, "n_out", 0).FromInstanceId);

        // A card that only consumed a stream leaves with its incoming cable as well.
        SceneGraph withoutOutput = SceneEdit.RemoveNode(updated, "n_out");
        SceneEdge survivor = Assert.Single(withoutOutput.Edges);
        Assert.Equal("n_src2", survivor.FromInstanceId);
        Assert.Equal("n_merge", survivor.ToInstanceId);
        Assert.DoesNotContain(withoutOutput.Edges, edge => edge.ToInstanceId == "n_out");
        Assert.Equal("n_src2", Cable(withoutOutput, "n_merge", 1).FromInstanceId);
    }

    [Fact]
    public void RemoveNode_OfAnUnknownId_ReturnsTheSameGraphInstance()
    {
        SceneGraph graph = Merged();

        Assert.Same(graph, SceneEdit.RemoveNode(graph, "n_missing"));
    }

    [Fact]
    public void RemoveNode_OfTheOnlyOutput_IsAllowed()
    {
        SceneGraph graph = Chain();

        // The editor edits; the compiler is what refuses a scene with nothing left to present.
        SceneGraph updated = SceneEdit.RemoveNode(graph, "n_out");

        Assert.Equal(-1, SceneEdit.IndexOfOutput(updated));
        Assert.Equal(2, updated.Nodes.Count);
        SceneEdge survivor = Assert.Single(updated.Edges);
        Assert.Equal("n_src", survivor.FromInstanceId);
        Assert.Equal("n_eff", survivor.ToInstanceId);
    }

    [Fact]
    public void MoveNode_PinsAnyFinitePositionIncludingNegativeSpace()
    {
        SceneGraph updated = SceneEdit.MoveNode(Chain(), "n_eff", 180.5, -40);

        SceneNode moved = updated.Nodes.Single(node => node.InstanceId == "n_eff");
        Assert.Equal<CanvasPosition?>(new CanvasPosition(180.5f, -40f), moved.Position);
        Assert.Null(updated.Nodes.Single(node => node.InstanceId == "n_src").Position);
        Assert.Equal(2, updated.Edges.Count); // pinning a card never rewires anything

        // Same pin twice is not a change, and a non-finite pin is rejected outright.
        Assert.Same(updated, SceneEdit.MoveNode(updated, "n_eff", 180.5, -40));
        Assert.Same(updated, SceneEdit.MoveNode(updated, "n_eff", double.NaN, 0));
        Assert.Same(updated, SceneEdit.MoveNode(updated, "n_missing", 10, 10));
    }

    [Fact]
    public void WouldCycle_DetectsABackEdge()
    {
        SceneGraph graph = Chain();

        // output -> effect, and the transitive output -> source: both fold the chain onto itself.
        Assert.True(SceneEdit.WouldCycle(graph, "n_out", "n_eff"));
        Assert.True(SceneEdit.WouldCycle(graph, "n_out", "n_src"));
        Assert.True(SceneEdit.WouldCycle(graph, "n_eff", "n_src"));
    }

    [Fact]
    public void WouldCycle_ReturnsFalseForAnUnrelatedPairAndUnknownIds()
    {
        SceneGraph graph = Merged();

        // The output is a sink: nothing downstream of it can ever come back round to a producer.
        Assert.False(SceneEdit.WouldCycle(graph, "n_src1", "n_out"));
        Assert.False(SceneEdit.WouldCycle(graph, "n_src2", "n_merge"));
        Assert.False(SceneEdit.WouldCycle(graph, "n_missing", "n_out"));
        Assert.False(SceneEdit.WouldCycle(graph, "n_src1", "n_missing"));
    }

    [Fact]
    public void AppendNode_AddsAnUnwiredNodeAndKeepsEdges()
    {
        SceneGraph graph = Chain();

        SceneGraph updated = SceneEdit.AppendNode(graph, Node("n_add", NodeKind.Effect));

        Assert.Equal(graph.Nodes.Count + 1, updated.Nodes.Count);
        Assert.Equal("n_add", updated.Nodes[^1].InstanceId);
        Assert.Equal(graph.Edges, updated.Edges);
        Assert.Equal(graph.ControlEdges, updated.ControlEdges);

        // Identity belongs to the validator: a duplicate id dies in Create, the graph stays put.
        Assert.Throws<SceneValidationException>(
            () => SceneEdit.AppendNode(graph, Node("n_eff", NodeKind.Effect)));
    }

    [Fact]
    public void InsertAndRemoveReroute_OnControlAndVideoEdges_PreservesModulationAndConnectivity()
    {
        SceneNode cam = Node("n_src", NodeKind.Source);
        SceneNode fx = new("n_eff", NodeKind.Effect, "fx.rgb_shift", true, SceneNode.EmptyParams);
        SceneNode outNode = Node("n_out", NodeKind.Output);
        SceneNode lfo = new("n_lfo", NodeKind.ControlSource, ControlNodeCatalog.SineId, true, SceneNode.EmptyParams);
        ControlEdge originalCtrl = ControlEdge.ForParam("n_lfo", "value", "n_eff", "amount") with
        {
            Amount = 0.75f,
            RangeMin = 0.2f,
            RangeMax = 0.8f,
            Invert = true,
        };
        SceneGraph graph = SceneGraph.Create(
            [cam, fx, outNode, lfo],
            [new SceneEdge("n_src", "n_eff", 0), new SceneEdge("n_eff", "n_out", 0)],
            [originalCtrl]);

        SceneNode rCtrl = new("r_ctrl", NodeKind.Reroute, SceneGraph.RerouteEffectId, true, SceneNode.EmptyParams);
        SceneGraph withCtrlReroute = SceneEdit.InsertRerouteOnControlEdge(graph, originalCtrl, rCtrl);
        Assert.Equal(2, withCtrlReroute.ControlEdges.Count);
        Assert.Contains(withCtrlReroute.ControlEdges, e =>
            e.FromInstanceId == "n_lfo" && e.ToInstanceId == "r_ctrl" && e.Amount == 1f && !e.Invert);
        Assert.Contains(withCtrlReroute.ControlEdges, e =>
            e.FromInstanceId == "r_ctrl" && e.ToInstanceId == "n_eff"
            && e.Amount == 0.75f && e.RangeMin == 0.2f && e.RangeMax == 0.8f && e.Invert);

        SceneGraph reconnectedCtrl = SceneEdit.RemoveRerouteReconnecting(withCtrlReroute, "r_ctrl");
        Assert.DoesNotContain(reconnectedCtrl.Nodes, n => n.InstanceId == "r_ctrl");
        ControlEdge restored = Assert.Single(reconnectedCtrl.ControlEdges);
        Assert.Equal("n_lfo", restored.FromInstanceId);
        Assert.Equal("n_eff", restored.ToInstanceId);
        Assert.True(restored.Invert);

        SceneNode rVideo = new("r_vid", NodeKind.Reroute, SceneGraph.RerouteEffectId, true, SceneNode.EmptyParams);
        SceneGraph withVideoReroute = SceneEdit.InsertOnEdge(reconnectedCtrl, "n_src", "n_eff", 0, rVideo);
        Assert.Contains(withVideoReroute.Edges, e => e.FromInstanceId == "n_src" && e.ToInstanceId == "r_vid");
        Assert.Contains(withVideoReroute.Edges, e => e.FromInstanceId == "r_vid" && e.ToInstanceId == "n_eff");

        SceneGraph reconnectedVideo = SceneEdit.RemoveRerouteReconnecting(withVideoReroute, "r_vid");
        Assert.Contains(reconnectedVideo.Edges, e => e.FromInstanceId == "n_src" && e.ToInstanceId == "n_eff");
    }
}
