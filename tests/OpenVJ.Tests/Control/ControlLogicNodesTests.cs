using System.Collections.Generic;
using Microsoft.Extensions.Time.Testing;
using OpenVJ.Control.Modulation;
using OpenVJ.Control.Transport;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;
using OpenVJ.Tests.Scene;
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

    [Theory]
    [InlineData(1f, 0.7f, 0.2f, 0.7f)]
    [InlineData(0f, 0.7f, 0.2f, 0.2f)]
    [InlineData(-0.5f, 0.7f, 0.2f, 0.7f)] // Unity truthiness: any non-zero value is true
    [InlineData(0.25f, 0.7f, 0.2f, 0.7f)] // 0.25 is true, unlike ctrl.switch's >= 0.5 gate
    public void Branch_PicksTrueOrFalseByPredicateTruthiness(float predicate, float whenTrue, float whenFalse, float expected)
    {
        Assert.Equal(expected, EvalBranch(predicate, whenTrue, whenFalse), 4);
    }

    [Fact]
    public void Branch_UnwiredPredicate_CountsAsFalse()
    {
        Assert.Equal(0.2f, EvalBranch(0f, 0.7f, 0.2f, wirePredicate: false), 4);
    }

    [Fact]
    public void Branch_NonFinitePredicate_CountsAsFalse()
    {
        Assert.Equal(0.2f, EvalBranch(float.NaN, 0.7f, 0.2f), 4);
        Assert.Equal(0.2f, EvalBranch(float.PositiveInfinity, 0.7f, 0.2f), 4);
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void NonFiniteValue_IsSanitizedInTelemetryAndSnapshots(float nonFinite)
    {
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("vin", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = nonFinite }),
            ],
            []);
        ControlGraphEvaluator evaluator = NewEvaluator();
        evaluator.Compile(graph, []);
        evaluator.Evaluate(in Frame);

        Assert.True(evaluator.TryGetPrimaryOutput("vin", out float primary));
        Assert.True(float.IsFinite(primary));
        Assert.Equal(0f, primary, 4);

        Dictionary<string, float> ports = new();
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(0f, ports["vin/out"], 4);

        Dictionary<string, float> snapshot = new();
        evaluator.SnapshotPrimaryOutputs(snapshot);
        Assert.Equal(0f, snapshot["vin"], 4);
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void NonFiniteValue_DoesNotModulateControlParamsOrVideoTargets(float nonFinite)
    {
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("amount", ParamType.Float, "Amount", 0.25f, 0f, 1f)]);
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("vin", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = nonFinite }),
                new SceneNode("vout", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = 0.25f }),
                SceneFixtures.Effect("e", "fx.a", parameters: new Dictionary<string, ParamValue>
                {
                    ["amount"] = ParamValue.Of(0.25f),
                }),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("e", "out")],
            [
                new ControlEdge("vin", "out", "vout", "value", Amount: 1f, Bipolar: false),
                new ControlEdge("vin", "out", "e", "amount", Amount: 1f, Bipolar: false),
            ]);

        ControlGraphEvaluator evaluator = NewEvaluator();
        evaluator.Compile(graph, [effect]);
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        layout.Resolve(null, in Frame, values);
        evaluator.ModulateVideoNode(2, layout, values, in Frame);

        Assert.Equal(0.25f, values[0].X, 4);
        Assert.True(evaluator.TryGetPrimaryOutput("vout", out float controlValue));
        Assert.Equal(0.25f, controlValue, 4);
    }

    [Fact]
    public void IsNanAndIsInfinite_DetectNonFiniteControlValues()
    {
        Assert.Equal(1f, EvalUnaryControl(ControlNodeCatalog.IsNaNId, float.NaN), 4);
        Assert.Equal(0f, EvalUnaryControl(ControlNodeCatalog.IsNaNId, float.PositiveInfinity), 4);
        Assert.Equal(0f, EvalUnaryControl(ControlNodeCatalog.IsNaNId, 0.5f), 4);

        Assert.Equal(1f, EvalUnaryControl(ControlNodeCatalog.IsInfiniteId, float.PositiveInfinity), 4);
        Assert.Equal(1f, EvalUnaryControl(ControlNodeCatalog.IsInfiniteId, float.NegativeInfinity), 4);
        Assert.Equal(0f, EvalUnaryControl(ControlNodeCatalog.IsInfiniteId, float.NaN), 4);
        Assert.Equal(0f, EvalUnaryControl(ControlNodeCatalog.IsInfiniteId, 0.5f), 4);
    }

    [Fact]
    public void IsNanAndIsInfinite_UnwiredInput_ReturnZero()
    {
        foreach (string id in new[] { ControlNodeCatalog.IsNaNId, ControlNodeCatalog.IsInfiniteId })
        {
            SceneGraph graph = SceneGraph.Create(
                [new SceneNode("guard", NodeKind.ControlProcessor, id, true, SceneNode.EmptyParams)],
                []);
            ControlGraphEvaluator evaluator = NewEvaluator();
            evaluator.Compile(graph, []);
            evaluator.Evaluate(in Frame);

            Assert.True(evaluator.TryGetPrimaryOutput("guard", out float output));
            Assert.Equal(0f, output, 4);
        }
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

        Assert.True(ControlNodeCatalog.TryGet(ControlNodeCatalog.BranchId, out ControlNodeDescriptor branch));
        Assert.Equal(("predicate", "true", "false"), (branch.Inputs[0].Id, branch.Inputs[1].Id, branch.Inputs[2].Id));
        Assert.Equal("out", Assert.Single(branch.Outputs).Id);

        foreach (string id in new[] { ControlNodeCatalog.IsNaNId, ControlNodeCatalog.IsInfiniteId })
        {
            Assert.True(ControlNodeCatalog.TryGet(id, out ControlNodeDescriptor guard));
            Assert.Equal("in", Assert.Single(guard.Inputs).Id);
            Assert.Equal("out", Assert.Single(guard.Outputs).Id);
        }
    }

    private static float EvalBranch(float predicate, float whenTrue, float whenFalse, bool wirePredicate = true)
    {
        var parameters = new Dictionary<string, ParamValue>();
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("vp", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = predicate }),
                new SceneNode("vt", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = whenTrue }),
                new SceneNode("vf", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = whenFalse }),
                new SceneNode("branch", NodeKind.ControlProcessor, ControlNodeCatalog.BranchId, true, parameters),
            ],
            [],
            wirePredicate
                ? [
                    new ControlEdge("vp", "out", "branch", "predicate", Amount: 1f, Bipolar: false),
                    new ControlEdge("vt", "out", "branch", "true", Amount: 1f, Bipolar: false),
                    new ControlEdge("vf", "out", "branch", "false", Amount: 1f, Bipolar: false),
                ]
                : [
                    new ControlEdge("vt", "out", "branch", "true", Amount: 1f, Bipolar: false),
                    new ControlEdge("vf", "out", "branch", "false", Amount: 1f, Bipolar: false),
                ]);
        ControlGraphEvaluator evaluator = NewEvaluator();
        evaluator.Compile(graph, []);
        evaluator.Evaluate(in Frame);
        Assert.True(evaluator.TryGetPrimaryOutput("branch", out float output));
        return output;
    }

    private static float EvalUnaryControl(string nodeId, float input)
    {
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("vin", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = input }),
                new SceneNode("node", NodeKind.ControlProcessor, nodeId, true, SceneNode.EmptyParams),
            ],
            [],
            [new ControlEdge("vin", "out", "node", "in", Amount: 1f, Bipolar: false)]);
        ControlGraphEvaluator evaluator = NewEvaluator();
        evaluator.Compile(graph, []);
        evaluator.Evaluate(in Frame);
        Assert.True(evaluator.TryGetPrimaryOutput("node", out float output));
        return output;
    }
}
