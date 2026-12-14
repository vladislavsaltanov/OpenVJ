using System.Collections.Generic;
using Microsoft.Extensions.Time.Testing;
using OpenVJ.Control.Modulation;
using OpenVJ.Control.Transport;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Control;

/// <summary>
/// Unity Shader Graph logic nodes for the control graph: Comparison (<c>ctrl.compare</c>), And, Or and Not.
/// </summary>
public sealed class ControlLogicNodesTests
{
    private static readonly FrameContext Frame = new(1, 0.016);

    private static float EvalCompare(float a, float b, int condition, float? aParam = null, float? constB = null)
    {
        Dictionary<string, ParamValue> parameters = new()
        {
            ["condition"] = ParamValue.Of(condition),
        };
        if (constB is { } cb)
            parameters["constB"] = ParamValue.Of(cb);

        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("va", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = aParam ?? a }),
                new SceneNode("vb", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = b }),
                new SceneNode("cmp", NodeKind.ControlProcessor, ControlNodeCatalog.CompareId, true, parameters),
            ],
            [],
            [
                new ControlEdge("va", "out", "cmp", "a", Amount: 1f, Bipolar: false),
                new ControlEdge("vb", "out", "cmp", "b", Amount: 1f, Bipolar: false),
            ]);
        ControlGraphEvaluator evaluator = NewEvaluator();
        evaluator.Compile(graph, []);
        evaluator.Evaluate(in Frame);
        Assert.True(evaluator.TryGetPrimaryOutput("cmp", out float output));
        return output;
    }

    private static ControlGraphEvaluator NewEvaluator()
        => new(new TransportClock(new FakeTimeProvider()));

    [Theory]
    [InlineData(0, 1f, 1f, 1f)] // Equal
    [InlineData(0, 1f, 2f, 0f)]
    [InlineData(1, 1f, 2f, 1f)] // NotEqual
    [InlineData(2, 1f, 2f, 1f)] // Less
    [InlineData(2, 2f, 1f, 0f)]
    [InlineData(3, 2f, 2f, 1f)] // LessOrEqual
    [InlineData(4, 2f, 1f, 1f)] // Greater
    [InlineData(4, 1f, 2f, 0f)]
    [InlineData(5, 2f, 2f, 1f)] // GreaterOrEqual
    [InlineData(5, 1f, 2f, 0f)]
    public void Compare_MatchesUnityComparisonConditions(int condition, float a, float b, float expected)
    {
        Assert.Equal(expected, EvalCompare(a, b, condition), 4);
    }

    [Fact]
    public void Compare_UnwiredB_UsesConstBFallback()
    {
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("va", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = 1f }),
                new SceneNode("cmp", NodeKind.ControlProcessor, ControlNodeCatalog.CompareId, true,
                    new Dictionary<string, ParamValue> { ["condition"] = 2f, ["constB"] = 2f }),
            ],
            [],
            [new ControlEdge("va", "out", "cmp", "a", Amount: 1f, Bipolar: false)]);
        ControlGraphEvaluator evaluator = NewEvaluator();
        evaluator.Compile(graph, []);
        evaluator.Evaluate(in Frame);

        Assert.True(evaluator.TryGetPrimaryOutput("cmp", out float output));
        Assert.Equal(1f, output, 4);
    }

    [Theory]
    [InlineData("ctrl.and", 1f, 1f, 1f)]
    [InlineData("ctrl.and", 1f, 0f, 0f)]
    [InlineData("ctrl.and", 0f, 1f, 0f)]
    [InlineData("ctrl.and", 0f, 0f, 0f)]
    [InlineData("ctrl.or", 1f, 0f, 1f)]
    [InlineData("ctrl.or", 0f, 1f, 1f)]
    [InlineData("ctrl.or", 0f, 0f, 0f)]
    [InlineData("ctrl.or", 2f, 3f, 1f)]
    public void LogicAndOr_MatchUnityBooleanNodes(string id, float a, float b, float expected)
    {
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("va", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = a }),
                new SceneNode("vb", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = b }),
                new SceneNode("logic", NodeKind.ControlProcessor, id, true, SceneNode.EmptyParams),
            ],
            [],
            [
                new ControlEdge("va", "out", "logic", "a", Amount: 1f, Bipolar: false),
                new ControlEdge("vb", "out", "logic", "b", Amount: 1f, Bipolar: false),
            ]);
        ControlGraphEvaluator evaluator = NewEvaluator();
        evaluator.Compile(graph, []);
        evaluator.Evaluate(in Frame);

        Assert.True(evaluator.TryGetPrimaryOutput("logic", out float output));
        Assert.Equal(expected, output, 4);
    }

    [Theory]
    [InlineData(0f, 1f)]
    [InlineData(1f, 0f)]
    [InlineData(0.25f, 0f)]
    public void LogicNot_ReturnsOppositeOfTruthiness(float input, float expected)
    {
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("vin", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = input }),
                new SceneNode("not", NodeKind.ControlProcessor, ControlNodeCatalog.NotId, true, SceneNode.EmptyParams),
            ],
            [],
            [new ControlEdge("vin", "out", "not", "in", Amount: 1f, Bipolar: false)]);
        ControlGraphEvaluator evaluator = NewEvaluator();
        evaluator.Compile(graph, []);
        evaluator.Evaluate(in Frame);

        Assert.True(evaluator.TryGetPrimaryOutput("not", out float output));
        Assert.Equal(expected, output, 4);
    }

    [Fact]
    public void LogicNodes_ExposeUnityPortsAndControls()
    {
        Assert.True(ControlNodeCatalog.TryGet(ControlNodeCatalog.CompareId, out ControlNodeDescriptor compare));
        Assert.Equal(NodeKind.ControlProcessor, compare.Kind);
        Assert.Equal(2, compare.Inputs.Count);
        Assert.Equal(("a", "b"), (compare.Inputs[0].Id, compare.Inputs[1].Id));
        Assert.Equal("out", Assert.Single(compare.Outputs).Id);
        Assert.Contains(compare.Params, p => p.Id == "condition");
        Assert.Contains(compare.Params, p => p.Id == "constB");

        foreach (string id in new[] { ControlNodeCatalog.AndId, ControlNodeCatalog.OrId })
        {
            Assert.True(ControlNodeCatalog.TryGet(id, out ControlNodeDescriptor descriptor));
            Assert.Equal(("a", "b"), (descriptor.Inputs[0].Id, descriptor.Inputs[1].Id));
            Assert.Equal("out", Assert.Single(descriptor.Outputs).Id);
        }

        Assert.True(ControlNodeCatalog.TryGet(ControlNodeCatalog.NotId, out ControlNodeDescriptor not));
        Assert.Equal("in", Assert.Single(not.Inputs).Id);
        Assert.Equal("out", Assert.Single(not.Outputs).Id);
    }
}
