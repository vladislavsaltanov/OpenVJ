using System.Collections.Generic;
using Microsoft.Extensions.Time.Testing;
using OpenVJ.Control.Banks;
using OpenVJ.Control.Modulation;
using OpenVJ.Control.Transport;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;
using OpenVJ.Tests.Scene;
using Xunit;

namespace OpenVJ.Tests.Control;

/// <summary>
/// <c>ctrl.custom</c>: expression node compilation, argument slots/defaults, zero-allocation evaluation, bypass,
/// and compile-time error reporting.
/// </summary>
public sealed class CustomControlNodeTests
{
    private static SceneNode CustomNode(string id, string code, string inputName, params CustomArg[] args)
        => new(id, NodeKind.ControlProcessor, ControlNodeCatalog.CustomId, true,
            new Dictionary<string, ParamValue>(), Custom: new CustomNodeData(code, inputName, args));

    [Fact]
    public void CustomFormula_ReadsInputAndArgsWithDeclaredDefaults()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("amount", ParamType.Float, "Amount", 0f, 0f, 4f)]);

        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_val", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = 0.25f }),
                new SceneNode("c_custom", NodeKind.ControlProcessor, ControlNodeCatalog.CustomId, true,
                    new Dictionary<string, ParamValue> { ["arg0"] = 2f },
                    Custom: new CustomNodeData("in * gain + bias", "in",
                        [new CustomArg("gain", 0f), new CustomArg("bias", 0.5f)])),
                SceneFixtures.Effect("e", "fx.a"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("e", "out")],
            [
                new ControlEdge("c_val", "out", "c_custom", "in", Amount: 1f, Bipolar: false),
                new ControlEdge("c_custom", "out", "e", "amount", Amount: 0.25f, Bipolar: false),
            ]);

        ControlGraphEvaluator evaluator = new(clock);
        evaluator.Compile(graph, [effect]);

        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        FrameContext ctx = new(1, 0.016);
        layout.Resolve(null, in ctx, values);
        evaluator.ModulateVideoNode(2, layout, values, in ctx);

        // 0.25 * 2 + 0.5 (arg1 absent -> declared default)
        Assert.Equal(1.0f, values[0].X, 4);
        Assert.True(evaluator.TryGetPrimaryOutput("c_custom", out float output));
        Assert.Equal(1.0f, output, 4);
        Assert.False(evaluator.TryGetNodeError("c_custom", out _));
    }

    [Fact]
    public void CustomFormula_ConstantExpression_IsValidWithoutWiredInput()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("amount", ParamType.Float, "Amount", 0f, 0f, 4f)]);

        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_const", NodeKind.ControlProcessor, ControlNodeCatalog.CustomId, true,
                    SceneNode.EmptyParams, Custom: new CustomNodeData("2 + 2", "in", [])),
                SceneFixtures.Effect("e", "fx.a"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("e", "out")],
            [new ControlEdge("c_const", "out", "e", "amount", Amount: 0.25f, Bipolar: false)]);

        ControlGraphEvaluator evaluator = new(clock);
        evaluator.Compile(graph, [effect]);

        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        FrameContext ctx = new(1, 0.016);
        layout.Resolve(null, in ctx, values);
        evaluator.ModulateVideoNode(1, layout, values, in ctx);

        Assert.Equal(1f, values[0].X, 4);
    }

    [Fact]
    public void CustomFormula_EvaluatesWithZeroAllocations()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("amount", ParamType.Float, "Amount", 0f, 0f, 4f)]);

        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_val", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = 0.3f }),
                new SceneNode("c_custom", NodeKind.ControlProcessor, ControlNodeCatalog.CustomId, true,
                    new Dictionary<string, ParamValue> { ["arg0"] = 1.5f },
                    Custom: new CustomNodeData("clamp(in * a + sin(pi * in), 0, 4)", "in",
                        [new CustomArg("a", 1f)])),
                SceneFixtures.Effect("e", "fx.a"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("e", "out")],
            [
                new ControlEdge("c_val", "out", "c_custom", "in", Amount: 1f, Bipolar: false),
                new ControlEdge("c_custom", "out", "e", "amount", Amount: 0.25f, Bipolar: false, RangeMin: 0f, RangeMax: 0f),
            ]);

        ControlGraphEvaluator evaluator = new(clock);
        evaluator.Compile(graph, [effect]);
        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();

        FrameContext warm = new(0, 0.0);
        layout.Resolve(null, in warm, values);
        evaluator.ModulateVideoNode(2, layout, values, in warm);

        long allocBefore = System.GC.GetAllocatedBytesForCurrentThread();
        for (int frame = 1; frame <= 10; frame++)
        {
            FrameContext ctx = new(frame, frame * (1.0 / 60.0));
            layout.Resolve(null, in ctx, values);
            evaluator.ModulateVideoNode(2, layout, values, in ctx);
        }
        long allocAfter = System.GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, allocAfter - allocBefore);
        float expected = System.Math.Clamp(0.3f * 1.5f + System.MathF.Sin(System.MathF.PI * 0.3f), 0f, 4f);
        Assert.Equal(expected, values[0].X, 4);
    }

    [Fact]
    public void CustomFormula_ParseError_YieldsZeroAndReportsError()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("amount", ParamType.Float, "Amount", 0f, 0f, 4f)]);

        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_val", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = 0.5f }),
                new SceneNode("c_bad", NodeKind.ControlProcessor, ControlNodeCatalog.CustomId, true,
                    SceneNode.EmptyParams,
                    Custom: new CustomNodeData("in + bogus", "in", [])),
                SceneFixtures.Effect("e", "fx.a"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("e", "out")],
            [
                new ControlEdge("c_val", "out", "c_bad", "in", Amount: 1f, Bipolar: false),
                new ControlEdge("c_bad", "out", "e", "amount", Amount: 0.25f, Bipolar: false),
            ]);

        ControlGraphEvaluator evaluator = new(clock);
        evaluator.Compile(graph, [effect]);

        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        FrameContext ctx = new(1, 0.016);
        layout.Resolve(null, in ctx, values);
        evaluator.ModulateVideoNode(2, layout, values, in ctx);

        Assert.Equal(0f, values[0].X, 4);
        Assert.True(evaluator.TryGetNodeError("c_bad", out string? error));
        Assert.Contains("bogus", error, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CustomProcessor_BypassPassesInputThrough()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("amount", ParamType.Float, "Amount", 0f, 0f, 4f)]);

        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_val", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = 0.4f }),
                new SceneNode("c_bypass", NodeKind.ControlProcessor, ControlNodeCatalog.CustomId, false,
                    SceneNode.EmptyParams, Custom: new CustomNodeData("in * 2", "in", [])),
                SceneFixtures.Effect("e", "fx.a"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("e", "out")],
            [
                new ControlEdge("c_val", "out", "c_bypass", "in", Amount: 1f, Bipolar: false),
                new ControlEdge("c_bypass", "out", "e", "amount", Amount: 0.25f, Bipolar: false),
            ]);

        ControlGraphEvaluator evaluator = new(clock);
        evaluator.Compile(graph, [effect]);

        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        FrameContext ctx = new(1, 0.016);
        layout.Resolve(null, in ctx, values);
        evaluator.ModulateVideoNode(2, layout, values, in ctx);

        Assert.Equal(0.4f, values[0].X, 4);
    }

    [Fact]
    public void CustomControlNode_CatalogEntryAndPerNodeDescriptor()
    {
        Assert.True(ControlNodeCatalog.TryGet("ctrl.custom", out ControlNodeDescriptor descriptor));
        Assert.Equal(NodeKind.ControlProcessor, descriptor.Kind);
        Assert.Equal(("in", PortKind.Scalar), (descriptor.Inputs[0].Id, descriptor.Inputs[0].Kind));
        Assert.Equal(("out", PortKind.Scalar), (descriptor.Outputs[0].Id, descriptor.Outputs[0].Kind));
        Assert.Equal(8, descriptor.Params.Count);
        Assert.Equal("arg0", descriptor.Params[0].Id);
        Assert.Equal("arg7", descriptor.Params[7].Id);
        Assert.Equal(-4f, descriptor.Params[0].Min);
        Assert.Equal(4f, descriptor.Params[0].Max);

        CustomNodeData data = new("in * amount", "in", [new CustomArg("amount", 2f)]);
        SceneNode node = new("c", NodeKind.ControlProcessor, "ctrl.custom", true, SceneNode.EmptyParams, Custom: data);

        Assert.True(ControlNodeCatalog.TryGetForNode(node, out ControlNodeDescriptor synthesized));
        Assert.Same(data, synthesized.Custom);
        Assert.Equal(descriptor.Id, synthesized.Id);
    }

    [Fact]
    public void CustomControlNode_DefaultDataIsValid()
    {
        CustomNodeData defaults = CustomNodeData.CreateDefault(CustomNodeDomain.Control);

        Assert.Null(CustomNodeRules.Validate(defaults, CustomNodeDomain.Control));
    }

    [Fact]
    public void DeckPair_CustomChange_SurvivesPositionUpdatePath()
    {
        FakeTimeProvider time = new();
        using DeckPair pair = new(SceneFixtures.Compiler(new FakeEffect(CustomNodeRules.VideoEffectId)),
            new TransportClock(time));

        SceneNode customNode = new("e", NodeKind.Effect, CustomNodeRules.VideoEffectId, true,
            SceneNode.EmptyParams, Custom: new CustomNodeData("Out.rgb *= 2.0;", "In", []));
        SceneGraph first = SceneGraph.Create(
            [SceneFixtures.Source("s", "src.camera.1"), customNode, SceneFixtures.Output("out")],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")]);
        pair.Load(Deck.A, new SceneBank("a", "A", first));
        pair.SetCrossfader(0f);

        SceneNode updatedNode = customNode with
        {
            Custom = new CustomNodeData("Out.rgb *= 3.0;", "In", [new CustomArg("a1", 1f)]),
        };
        SceneGraph updated = SceneGraph.Create(
            [SceneFixtures.Source("s", "src.camera.1"), updatedNode, SceneFixtures.Output("out")],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")]);

        Assert.False(pair.TryUpdatePositions(Deck.A, updated));
        Assert.True(pair.TryUpdateControlEdges(Deck.A, updated));

        CustomNodeData? live = pair.GraphOf(Deck.A).Nodes[1].Custom;
        Assert.NotNull(live);
        Assert.Equal("Out.rgb *= 3.0;", live!.Code);
        Assert.Equal(new CustomArg("a1", 1f), Assert.Single(live.Args));
    }
}
