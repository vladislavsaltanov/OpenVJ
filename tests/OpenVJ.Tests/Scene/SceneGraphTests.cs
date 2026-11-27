using OpenVJ.Core.Scene;
using Xunit;

namespace OpenVJ.Tests.Scene;

/// <summary>
/// Graph validation (plan task 1 / spec §7.1): a scene the UI can build by hand must either compile into a
/// plan or be rejected with a message the UI can show — never hang, never overflow the stack on a cycle.
/// </summary>
public sealed class SceneGraphTests
{
    [Fact]
    public void Empty_HasNoNodesAndEdges()
    {
        Assert.Empty(SceneGraph.Empty.Nodes);
        Assert.Empty(SceneGraph.Empty.Edges);
    }

    [Fact]
    public void Cycle_IsRejectedWithThePath()
    {
        SceneValidationException error = Assert.Throws<SceneValidationException>(() =>
        {
            SceneGraph.Create(
                [
                    SceneFixtures.Source("a", "src.camera.1"),
                    SceneFixtures.Effect("b", "fx.glitch"),
                    SceneFixtures.Effect("c", "fx.glitch"),
                ],
                [
                    SceneFixtures.Edge("a", "b"),
                    SceneFixtures.Edge("b", "c"),
                    SceneFixtures.Edge("c", "a"),
                ]);
        });

        Assert.Equal(new[] { "a", "b", "c" }, error.CyclePath);
        Assert.Contains("a", error.Message);
        Assert.Contains("b", error.Message);
        Assert.Contains("c", error.Message);
    }

    [Fact]
    public void SelfLoop_IsRejectedAsACycle()
    {
        SceneValidationException error = Assert.Throws<SceneValidationException>(() =>
        {
            SceneGraph.Create(
                [SceneFixtures.Effect("a", "fx.glitch")],
                [SceneFixtures.Edge("a", "a")]);
        });

        Assert.Equal(new[] { "a" }, error.CyclePath);
    }

    [Fact]
    public void DuplicateInstanceId_IsRejected()
    {
        SceneValidationException error = Assert.Throws<SceneValidationException>(() =>
        {
            SceneGraph.Create(
                [
                    SceneFixtures.Source("dup", "src.camera.1"),
                    SceneFixtures.Effect("dup", "fx.glitch"),
                ],
                Array.Empty<SceneEdge>());
        });

        Assert.Contains("dup", error.Message);
        Assert.Empty(error.CyclePath);
    }

    [Fact]
    public void EdgeToUnknownNode_IsRejected()
    {
        SceneValidationException error = Assert.Throws<SceneValidationException>(() =>
        {
            SceneGraph.Create(
                [SceneFixtures.Source("a", "src.camera.1")],
                [SceneFixtures.Edge("a", "ghost")]);
        });

        Assert.Contains("ghost", error.Message);
        Assert.Empty(error.CyclePath);
    }

    [Fact]
    public void MergePortThree_IsLegal()
    {
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Merge("m"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "m", 3), SceneFixtures.Edge("m", "out")]);

        Assert.Equal(2, graph.Edges.Count);
    }

    [Fact]
    public void MergePortFour_IsRejected()
    {
        SceneValidationException error = Assert.Throws<SceneValidationException>(() =>
        {
            SceneGraph.Create(
                [
                    SceneFixtures.Source("s", "src.camera.1"),
                    SceneFixtures.Merge("m"),
                    SceneFixtures.Output("out"),
                ],
                [SceneFixtures.Edge("s", "m", 4), SceneFixtures.Edge("m", "out")]);
        });

        Assert.Contains("port", error.Message);
    }

    [Fact]
    public void PortOnANonMergeNodeOtherThanZero_IsRejected()
    {
        SceneValidationException error = Assert.Throws<SceneValidationException>(() =>
        {
            SceneGraph.Create(
                [
                    SceneFixtures.Source("s", "src.camera.1"),
                    SceneFixtures.Effect("e", "fx.glitch"),
                ],
                [SceneFixtures.Edge("s", "e", 1)]);
        });

        Assert.Contains("port", error.Message);
    }

    [Fact]
    public void PortWiredTwice_IsRejected()
    {
        SceneValidationException error = Assert.Throws<SceneValidationException>(() =>
        {
            SceneGraph.Create(
                [
                    SceneFixtures.Source("a", "src.camera.1"),
                    SceneFixtures.Source("b", "src.camera.bg"),
                    SceneFixtures.Merge("m"),
                ],
                [SceneFixtures.Edge("a", "m", 0), SceneFixtures.Edge("b", "m", 0)]);
        });

        Assert.Contains("already wired", error.Message);
    }

    [Fact]
    public void OutputAsProducerAndSourceAsConsumer_AreRejected()
    {
        Assert.Throws<SceneValidationException>(() => SceneGraph.Create(
            [
                SceneFixtures.Output("out"),
                SceneFixtures.Effect("e", "fx.glitch"),
            ],
            [SceneFixtures.Edge("out", "e")]));

        Assert.Throws<SceneValidationException>(() => SceneGraph.Create(
            [
                SceneFixtures.Effect("e", "fx.glitch"),
                SceneFixtures.Source("s", "src.camera.1"),
            ],
            [SceneFixtures.Edge("e", "s")]));
    }

    [Fact]
    public void CycleWithDeadEndDescendant_ReportsActualCycleNeverSelfLoop()
    {
        SceneValidationException error = Assert.Throws<SceneValidationException>(() => SceneGraph.Create(
            [
                SceneFixtures.Effect("a", "fx.glitch"),
                SceneFixtures.Effect("b", "fx.glitch"),
                SceneFixtures.Effect("dead", "fx.glitch"),
                SceneFixtures.Merge("m"),
            ],
            [
                SceneFixtures.Edge("a", "m", 0),
                SceneFixtures.Edge("m", "dead"),
                SceneFixtures.Edge("m", "b"),
                SceneFixtures.Edge("b", "a"),
            ]));

        Assert.NotNull(error.CyclePath);
        Assert.DoesNotContain("dead", error.CyclePath);
        Assert.True(error.CyclePath.Count >= 2);
    }
}
