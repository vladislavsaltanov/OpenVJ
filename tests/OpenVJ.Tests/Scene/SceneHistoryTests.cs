using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Scene;

public sealed class SceneHistoryTests
{
    private static SceneGraph GraphWithAmount(float amount, float x = 0f)
        => SceneGraph.Create(
            [
                new SceneNode("s", NodeKind.Source, "src.camera.1", true, SceneNode.EmptyParams),
                new SceneNode("e", NodeKind.Effect, "fx.glitch", true,
                    new Dictionary<string, ParamValue>(StringComparer.Ordinal) { ["amount"] = ParamValue.Of(amount) },
                    new CanvasPosition(x, 0f)),
                new SceneNode("out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
            ],
            [new SceneEdge("s", "e", 0), new SceneEdge("e", "out", 0)]);

    [Fact]
    public void RecordUndoRedo_TracksSnapshotsAndClearsRedoOnNewEdit()
    {
        SceneGraph g0 = GraphWithAmount(0.1f);
        SceneGraph g1 = GraphWithAmount(0.4f);
        SceneGraph g2 = GraphWithAmount(0.8f);
        SceneGraph g3 = GraphWithAmount(0.9f);

        SceneHistory history = new(g0);
        Assert.False(history.CanUndo);
        Assert.False(history.CanRedo);

        Assert.True(history.Record(g1, 100));
        Assert.True(history.Record(g2, 200));
        Assert.Equal(2, history.UndoCount);

        Assert.True(history.TryUndo(out SceneGraph u1));
        Assert.Same(g1, u1);
        Assert.True(history.CanRedo);

        Assert.True(history.Record(g3, 300));
        Assert.False(history.CanRedo);
        Assert.Same(g3, history.Current);

        Assert.True(history.TryUndo(out SceneGraph u2));
        Assert.Same(g1, u2);
        Assert.True(history.TryRedo(out SceneGraph r1));
        Assert.Same(g3, r1);
    }

    [Fact]
    public void Record_CoalescesWithinMergeWindowAndSplitsAfterExpiry()
    {
        SceneGraph g0 = GraphWithAmount(0.1f);
        SceneGraph g1 = GraphWithAmount(0.2f);
        SceneGraph g2 = GraphWithAmount(0.3f);
        SceneGraph g3 = GraphWithAmount(0.4f);

        SceneHistory history = new(g0);

        Assert.True(history.Record(g1, 1000, mergeKey: "param:e:amount"));
        Assert.True(history.Record(g2, 1300, mergeKey: "param:e:amount"));
        Assert.Equal(1, history.UndoCount);
        Assert.Same(g2, history.Current);

        // Past the 500 ms window starts a fresh Undo step.
        Assert.True(history.Record(g3, 1900, mergeKey: "param:e:amount"));
        Assert.Equal(2, history.UndoCount);

        Assert.True(history.TryUndo(out SceneGraph undone));
        Assert.Same(g2, undone);
        Assert.True(history.TryUndo(out SceneGraph baseGraph));
        Assert.Same(g0, baseGraph);
    }

    [Fact]
    public void Record_StructuralEditsNeverMergeAndNoOpIsIgnored()
    {
        SceneGraph g0 = GraphWithAmount(0.2f);
        SceneGraph g0Clone = GraphWithAmount(0.2f);
        SceneGraph g1 = GraphWithAmount(0.5f);
        SceneGraph g2 = GraphWithAmount(0.7f);

        SceneHistory history = new(g0);
        Assert.False(history.Record(g0Clone, 100));
        Assert.Equal(0, history.UndoCount);

        Assert.True(history.Record(g1, 100, mergeKey: null));
        Assert.True(history.Record(g2, 150, mergeKey: null));
        Assert.Equal(2, history.UndoCount);
    }

    [Fact]
    public void Gesture_CollapsesDragToSingleStepAndSkipsNoOp()
    {
        SceneGraph g0 = GraphWithAmount(0.1f, x: 10f);
        SceneGraph g1 = GraphWithAmount(0.1f, x: 90f);
        SceneGraph gSame = GraphWithAmount(0.1f, x: 10f);

        SceneHistory history = new(g0);
        history.BeginGesture(g0, "Move node");
        Assert.True(history.HasActiveGesture);
        Assert.True(history.CommitGesture(g1, 250));
        Assert.False(history.HasActiveGesture);
        Assert.Equal(1, history.UndoCount);

        history.BeginGesture(g1, "No-op move");
        Assert.False(history.CommitGesture(g1, 300));
        Assert.Equal(1, history.UndoCount);

        history.BeginGesture(g1, "Cancelled");
        history.CancelGesture();
        Assert.False(history.HasActiveGesture);

        Assert.True(history.TryUndo(out SceneGraph undone));
        Assert.True(SceneHistory.GraphEquals(gSame, undone));
    }

    [Fact]
    public void RingBuffer_EvictsOldestAtCapacity()
    {
        SceneGraph initial = GraphWithAmount(0f);
        SceneHistory history = new(initial, capacity: 3);

        history.Record(GraphWithAmount(1f), 10);
        history.Record(GraphWithAmount(2f), 20);
        history.Record(GraphWithAmount(3f), 30);
        history.Record(GraphWithAmount(4f), 40);

        Assert.Equal(3, history.UndoCount);
        Assert.True(history.TryUndo(out SceneGraph a));
        Assert.Equal(3f, a.Nodes[1].Params["amount"].X);
        Assert.True(history.TryUndo(out SceneGraph b));
        Assert.Equal(2f, b.Nodes[1].Params["amount"].X);
        Assert.True(history.TryUndo(out SceneGraph c));
        Assert.Equal(1f, c.Nodes[1].Params["amount"].X);
        Assert.False(history.TryUndo(out _));
    }
}
