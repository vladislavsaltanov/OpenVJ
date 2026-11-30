using Microsoft.Extensions.Time.Testing;
using OpenVJ.Control.Banks;
using OpenVJ.Control.Commands;
using OpenVJ.Control.Modulation;
using OpenVJ.Control.Transport;
using OpenVJ.Core.Modulation;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;
using OpenVJ.Tests.Scene;
using Xunit;

namespace OpenVJ.Tests.Control;

/// <summary>
/// Modular control graph evaluation tests (TZ §4, §5): verifies all 7 control nodes, signal chaining,
/// parameter-on-parameter modulation, zero-alloc frame evaluation, and DeckPair integration.
/// </summary>
public sealed class ControlGraphEvaluatorTests
{
    [Fact]
    public void AudioChain_AudioInToAudioReactToMath_ModulatesVideoParamZeroAlloc()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("amount", ParamType.Float, "Amount", 0f, 0f, 1f)]);
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_in", NodeKind.ControlSource, ControlNodeCatalog.AudioInId, true,
                    new Dictionary<string, ParamValue> { ["gain"] = 2f, ["smooth"] = 0f }),
                new SceneNode("c_react", NodeKind.ControlProcessor, ControlNodeCatalog.AudioReactId, true,
                    new Dictionary<string, ParamValue>
                    {
                        ["band"] = 2f, // Bass (bands 2..4)
                        ["threshold"] = 0.2f,
                        ["attackMs"] = 1f,
                        ["releaseMs"] = 50f,
                    }),
                new SceneNode("c_math", NodeKind.ControlProcessor, ControlNodeCatalog.MathId, true,
                    new Dictionary<string, ParamValue>
                    {
                        ["op"] = 0f, // Multiply
                        ["constB"] = 0.5f,
                    }),
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.a"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")],
            [
                new ControlEdge("c_in", "spectrum", "c_react", "spectrum", Amount: 1f, Bipolar: false),
                new ControlEdge("c_react", "envelope", "c_math", "a", Amount: 1f, Bipolar: false),
                new ControlEdge("c_math", "out", "e", "amount", Amount: 1f, Bipolar: false),
            ]);

        ControlGraphEvaluator evaluator = new(clock);
        FakeProbe probe = new() { Bands = [0f, 0f, 0.4f, 0.4f, 0.4f] }; // * gain(2) = 0.8 -> gated (0.8-0.2)/0.8 = 0.75
        evaluator.Input = probe;
        evaluator.Compile(graph, [effect]);

        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();

        // Warm up once before measuring steady-state allocations on the render thread.
        FrameContext f0 = new(0, 0.0);
        layout.Resolve(null, in f0, values);
        evaluator.ModulateVideoNode(4, layout, values, in f0);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int frame = 1; frame <= 10; frame++)
        {
            FrameContext ctx = new(frame, frame * (1.0 / 60.0));
            layout.Resolve(null, in ctx, values);
            evaluator.ModulateVideoNode(4, layout, values, in ctx);
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, allocAfter - allocBefore);
        Assert.True(values[0].X > 0.35f && values[0].X <= 0.4f, $"expected ~0.375, got {values[0].X}");
        Assert.True(evaluator.TryGetPrimaryOutput("c_in", out float gainOut) && gainOut > 0f);
        Assert.True(evaluator.TryGetPrimaryOutput("c_math", out float mathOut) && mathOut > 0.35f);
    }

    [Fact]
    public void MixAndRandomAndMidiNodes_ProduceExpectedOutputs()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time, bpm: 120.0);
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("gain", ParamType.Float, "Gain", 0f, 0f, 2f)]);

        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_midi", NodeKind.ControlSource, ControlNodeCatalog.MidiInId, true,
                    new Dictionary<string, ParamValue> { ["channel"] = 0f, ["controller"] = 74f, ["mode"] = 0f }),
                new SceneNode("c_rnd", NodeKind.ControlSource, ControlNodeCatalog.RandomId, true,
                    new Dictionary<string, ParamValue> { ["mode"] = 0f, ["rateHz"] = 2f, ["seed"] = 7f }),
                new SceneNode("c_mix", NodeKind.ControlProcessor, ControlNodeCatalog.MixId, true,
                    new Dictionary<string, ParamValue> { ["mode"] = 1f, ["weight0"] = 1f, ["weight1"] = 1f }), // Average
                SceneFixtures.Effect("e", "fx.a"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("e", "out")],
            [
                new ControlEdge("c_midi", "value", "c_mix", "in0", Amount: 1f, Bipolar: false),
                new ControlEdge("c_rnd", "value", "c_mix", "in1", Amount: 1f, Bipolar: false),
                new ControlEdge("c_mix", "out", "e", "gain", Amount: 1f, Bipolar: false),
            ]);

        ControlGraphEvaluator evaluator = new(clock);
        evaluator.Input = new FakeProbe { Controller = 0.8f };
        evaluator.Compile(graph, [effect]);

        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        FrameContext ctx = new(1, 0.25);
        layout.Resolve(null, in ctx, values);
        evaluator.ModulateVideoNode(3, layout, values, in ctx);

        Assert.True(evaluator.TryGetPrimaryOutput("c_rnd", out float rndVal));
        Assert.InRange(rndVal, 0f, 1f);
        Assert.True(evaluator.TryGetPrimaryOutput("c_mix", out float mixVal));
        Assert.Equal((0.8f + rndVal) * 0.5f, mixVal, 4);
        Assert.Equal(mixVal * 2f, values[0].X, 4);
    }

    [Fact]
    public void MidiIn_SoftTakeover_HoldsUntilControllerCrossesLastOutput()
    {
        float[] outputs = RunMidiContinuous(softTakeover: true, 0.2f, 0.5f, 0.1f, 0.3f);

        Assert.Equal(0.2f, outputs[0], 3);
        Assert.Equal(0.2f, outputs[1], 3);
        Assert.Equal(0.1f, outputs[2], 3);
        Assert.Equal(0.3f, outputs[3], 3); // pickup latches: the knob is followed from here on
    }

    [Fact]
    public void MidiIn_SoftTakeover_FollowsAfterPickup()
    {
        float[] outputs = RunMidiContinuous(softTakeover: true, 0.4f, 0.5f, 0.4f, 0.6f, 0.7f);

        Assert.Equal(new[] { 0.4f, 0.4f, 0.4f, 0.6f, 0.7f }, outputs);
    }

    [Fact]
    public void MidiIn_WithoutSoftTakeover_TracksEveryValue()
    {
        float[] outputs = RunMidiContinuous(softTakeover: false, 0.2f, 0.5f, 0.1f, 0.3f);

        Assert.Equal(new[] { 0.2f, 0.5f, 0.1f, 0.3f }, outputs);
    }

    private static float[] RunMidiContinuous(bool softTakeover, params float[] controllers)
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time, bpm: 120.0);
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_midi", NodeKind.ControlSource, ControlNodeCatalog.MidiInId, true,
                    new Dictionary<string, ParamValue>
                    {
                        ["channel"] = 0f,
                        ["controller"] = 74f,
                        ["mode"] = 0f,
                        ["softTakeover"] = softTakeover ? 1f : 0f,
                    }),
                SceneFixtures.Effect("e", "fx.a"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("e", "out")]);
        FakeProbe probe = new();
        ControlGraphEvaluator evaluator = new(clock) { Input = probe };
        evaluator.Compile(graph, [new FakeEffect("fx.a")]);

        float[] outputs = new float[controllers.Length];
        for (int i = 0; i < controllers.Length; i++)
        {
            probe.Controller = controllers[i];
            evaluator.Evaluate(new FrameContext(i, i / 60.0));
            Assert.True(evaluator.TryGetPrimaryOutput("c_midi", out outputs[i]));
        }

        return outputs;
    }

    [Fact]
    public void MidiIn_SoftTakeover_ReanchorsAfterToggleMode()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time, bpm: 120.0);
        SceneNode midi = new("c_midi", NodeKind.ControlSource, ControlNodeCatalog.MidiInId, true,
            new Dictionary<string, ParamValue>
            {
                ["channel"] = 0f, ["controller"] = 74f, ["mode"] = 0f, ["softTakeover"] = 1f,
            });
        SceneGraph SceneWith(SceneNode node) => SceneGraph.Create(
            [node, SceneFixtures.Effect("e", "fx.a"), SceneFixtures.Output("out")],
            [SceneFixtures.Edge("e", "out")]);

        FakeProbe probe = new() { Controller = 0.4f };
        ControlGraphEvaluator evaluator = new(clock) { Input = probe };
        evaluator.Compile(SceneWith(midi), [new FakeEffect("fx.a")]);

        evaluator.Evaluate(new FrameContext(0, 0.0));
        Assert.True(evaluator.TryGetPrimaryOutput("c_midi", out float initial));
        Assert.Equal(0.4f, initial, 3);

        Assert.True(evaluator.UpdateNodeParams(SceneWith(midi with
        {
            Params = new Dictionary<string, ParamValue>
            {
                ["channel"] = 0f, ["controller"] = 74f, ["mode"] = 3f, ["softTakeover"] = 1f,
            },
        })));
        probe.Gate = 1f;
        evaluator.Evaluate(new FrameContext(1, 1.0 / 60.0));

        Assert.True(evaluator.UpdateNodeParams(SceneWith(midi with
        {
            Params = new Dictionary<string, ParamValue>
            {
                ["channel"] = 0f, ["controller"] = 74f, ["mode"] = 0f, ["softTakeover"] = 1f,
            },
        })));
        probe.Gate = 0f;
        probe.Controller = 0.3f;
        evaluator.Evaluate(new FrameContext(2, 2.0 / 60.0));

        Assert.True(evaluator.TryGetPrimaryOutput("c_midi", out float after));
        Assert.Equal(0.3f, after, 3);
    }

    [Fact]
    public void DeckPair_ControlNodeParamEditAndMergeModulation_WorkInPlace()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time, bpm: 120.0);
        FakeEffect mergeDesc = new("core.merge", parameters:
        [
            new EffectParam("blendMode", ParamType.Enum, "Blend Mode", 0, 0f, 6f, 1f),
            new EffectParam("opacity", ParamType.Float, "Opacity", 0f, 0f, 1f),
            new EffectParam("swapInputs", ParamType.Toggle, "Swap", false),
        ]);
        using DeckPair pair = new(SceneFixtures.Compiler(mergeDesc), clock);

        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_sin", NodeKind.ControlSource, ControlNodeCatalog.SineId, true,
                    new Dictionary<string, ParamValue> { ["rateHz"] = 1f, ["tempoSynced"] = 1f, ["bipolar"] = 0f }),
                SceneFixtures.Source("s1", "src.camera.1"),
                SceneFixtures.Source("s2", "src.camera.bg"),
                SceneFixtures.Merge("m"),
                SceneFixtures.Output("out"),
            ],
            [
                SceneFixtures.Edge("s1", "m", 0),
                SceneFixtures.Edge("s2", "m", 1),
                SceneFixtures.Edge("m", "out"),
            ],
            [
                new ControlEdge("c_sin", "value", "m", "opacity", Amount: 1f, Bipolar: false),
            ]);

        pair.Load(Deck.A, new SceneBank("b", "Test", graph));
        pair.SetEditDeck(Deck.A);

        // Edit control node parameter (rateHz -> slot 1 on ctrl.sine) via FrameCommand.
        Assert.True(pair.ApplyCommand(new FrameCommand(CommandKind.SetParam, 0, 1, 2f, float.NaN)));
        pair.FlushEdits();
        Assert.Equal(2f, pair.GraphOf(Deck.A).Nodes[0].Params["rateHz"].X);

        FakeSourceProvider sources = new();
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(1, 64, 64);
        sources.Sources["src.camera.bg"] = FakeRenderContext.Texture(2, 64, 64);
        FakeRenderContext render = new();

        // At t=0.0625s (1/8 beat at 120 BPM) and rateHz=2, cycle=0.25 -> sin(pi/2)=1 -> unipolar=(1+1)/2=1.
        time.Advance(TimeSpan.FromMilliseconds(62.5));
        Assert.True(pair.Render(new FrameContext(1, 0.0625), render, sources, FakeRenderContext.Texture(50, 64, 64)));
        MergeCall merge = Assert.Single(render.Merges);
        Assert.Equal(1f, merge.Opacity, 3);
    }

    [Fact]
    public void MathAdd_UnwiredB_UsesConstB()
    {
        (float outValue, _) = RunMath(ControlNodeCatalog.MathAddId,
            mathParams: new Dictionary<string, ParamValue> { ["constB"] = 0.5f });

        // A = Controller (0.6) + constB (0.5). The node output is 1.1; the default 0..1 source window
        // clips it to 1 at the video edge, which is downstream behavior and not this node's contract.
        Assert.Equal(1.1f, outValue, 4);
    }

    [Fact]
    public void MathSub_UnwiredB_UsesConstB()
    {
        (float outValue, ParamValue[] values) = RunMath(ControlNodeCatalog.MathSubId,
            mathParams: new Dictionary<string, ParamValue> { ["constB"] = 0.5f });

        Assert.Equal(0.1f, outValue, 4); // 0.6 - 0.5; an add implementation would yield 1.1
        Assert.Equal(0.1f, values[0].X, 4); // the valid slot modulates the target
    }

    [Fact]
    public void MathMul_UnwiredB_UsesConstB()
    {
        (float outValue, _) = RunMath(ControlNodeCatalog.MathMulId,
            mathParams: new Dictionary<string, ParamValue> { ["constB"] = 2f });

        Assert.Equal(1.2f, outValue, 4); // 0.6 * 2; add/sub/div would yield 2.6 / -1.4 / 0.3
    }

    [Fact]
    public void MathDiv_UnwiredB_UsesConstB()
    {
        (float outValue, ParamValue[] values) = RunMath(ControlNodeCatalog.MathDivId,
            mathParams: new Dictionary<string, ParamValue> { ["constB"] = 2f });

        Assert.Equal(0.3f, outValue, 4); // 0.6 / 2; a mul implementation would yield 1.2
        Assert.Equal(0.3f, values[0].X, 4);
    }

    [Fact]
    public void MathMul_BothWired_MultipliesInputsAndKeepsTheFramePathZeroAlloc()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time, bpm: 120.0);
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("amount", ParamType.Float, "Amount", 0f, 0f, 2f)]);
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_midi", NodeKind.ControlSource, ControlNodeCatalog.MidiInId, true,
                    new Dictionary<string, ParamValue> { ["channel"] = 0f, ["controller"] = 74f, ["mode"] = 0f }),
                new SceneNode("c_audio", NodeKind.ControlSource, ControlNodeCatalog.AudioInId, true,
                    new Dictionary<string, ParamValue> { ["gain"] = 2f, ["smooth"] = 0f }),
                new SceneNode("c_math", NodeKind.ControlProcessor, ControlNodeCatalog.MathMulId, true,
                    SceneNode.EmptyParams),
                SceneFixtures.Effect("e", "fx.a"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("e", "out")],
            [
                new ControlEdge("c_midi", "value", "c_math", "a", Amount: 1f, Bipolar: false),
                new ControlEdge("c_audio", "level", "c_math", "b", Amount: 1f, Bipolar: false),
                // Amount 0.5 maps the unit signal onto the 0..2 amount range 1:1, so values[0].X is the node output.
                new ControlEdge("c_math", "out", "e", "amount", Amount: 0.5f, Bipolar: false),
            ]);

        ControlGraphEvaluator evaluator = new(clock)
        {
            Input = new FakeProbe { Controller = 0.6f, Bands = [0.25f, 0.25f] }, // B = peak 0.25 * gain 2 = 0.5
        };
        evaluator.Compile(graph, [effect]);

        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();

        FrameContext warm = new(0, 0.0);
        layout.Resolve(null, in warm, values);
        evaluator.ModulateVideoNode(3, layout, values, in warm);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int frame = 1; frame <= 10; frame++)
        {
            FrameContext ctx = new(frame, frame * (1.0 / 60.0));
            layout.Resolve(null, in ctx, values);
            evaluator.ModulateVideoNode(3, layout, values, in ctx);
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, allocAfter - allocBefore);
        Assert.True(evaluator.TryGetPrimaryOutput("c_math", out float outValue));
        Assert.Equal(0.3f, outValue, 4); // 0.6 * 0.5; a div implementation would yield 1.2
        Assert.Equal(0.3f, values[0].X, 4);
    }

    [Fact]
    public void MathDiv_ByZero_YieldsZero()
    {
        (float byZero, _) = RunMath(ControlNodeCatalog.MathDivId, wireB: true, bands: [0f, 0f]);
        Assert.Equal(0f, byZero, 4);

        // 0 / 0 must yield 0, not NaN.
        (float zeroOverZero, _) = RunMath(ControlNodeCatalog.MathDivId, wireB: true, bands: [0f, 0f], controller: 0f);
        Assert.Equal(0f, zeroOverZero, 4);
    }

    [Theory]
    [InlineData(ControlNodeCatalog.MathAddId)]
    [InlineData(ControlNodeCatalog.MathSubId)]
    [InlineData(ControlNodeCatalog.MathMulId)]
    [InlineData(ControlNodeCatalog.MathDivId)]
    public void MathNodes_UnwiredB_UseDescriptorDefaults(string nodeId)
    {
        (float outValue, _) = RunMath(nodeId);

        // EmptyParams resolves constB from the descriptor: 0 for add/sub, 1 for mul/div.
        Assert.Equal(0.6f, outValue, 4);
    }

    [Fact]
    public void MathNodes_UnwiredBothInputs_LeaveTheTargetUntouched()
    {
        (float outValue, ParamValue[] values) = RunMath(ControlNodeCatalog.MathAddId,
            wireA: false, wireB: false, amountDefault: 0.25f);

        // The node still writes 0, but its slot is invalid (valid = hasA || hasB), so the video
        // edge does not modulate: the target keeps its resolved default.
        Assert.Equal(0f, outValue, 4);
        Assert.Equal(0.25f, values[0].X, 4);
    }

    [Fact]
    public void MathAdd_BOnlyWired_AddsFromZeroAndStaysValid()
    {
        (float outValue, ParamValue[] values) = RunMath(ControlNodeCatalog.MathAddId,
            wireA: false, wireB: true, bands: [0.5f, 0.5f]); // B = peak 0.5 * gain 2 = 1.0

        Assert.Equal(1f, outValue, 4); // A = 0 + B
        Assert.Equal(1f, values[0].X, 4); // the B-only slot is valid: hasA || hasB
    }

    [Theory]
    [InlineData(ControlNodeCatalog.MathAddId)]
    [InlineData(ControlNodeCatalog.MathSubId)]
    [InlineData(ControlNodeCatalog.MathMulId)]
    [InlineData(ControlNodeCatalog.MathDivId)]
    public void MathNodes_Disabled_PassInputAThrough(string nodeId)
    {
        (float outValue, ParamValue[] values) = RunMath(nodeId, enabled: false);

        Assert.Equal(0.6f, outValue, 4); // bypass passes A regardless of the op and constB
        Assert.Equal(0.6f, values[0].X, 4); // the bypassed slot stays valid
    }

    /// <summary>Builds a one-math-node graph (optional MIDI → A, optional audio → B) and runs one frame.</summary>
    private static (float Out, ParamValue[] Values) RunMath(
        string nodeId,
        bool enabled = true,
        bool wireA = true,
        bool wireB = false,
        Dictionary<string, ParamValue>? mathParams = null,
        float controller = 0.6f,
        float[]? bands = null,
        float amountDefault = 0f)
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time, bpm: 120.0);
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("amount", ParamType.Float, "Amount", amountDefault, 0f, 2f)]);

        List<SceneNode> nodes =
        [
            new SceneNode("c_math", NodeKind.ControlProcessor, nodeId, enabled, mathParams ?? SceneNode.EmptyParams),
            SceneFixtures.Effect("e", "fx.a"),
            SceneFixtures.Output("out"),
        ];
        List<ControlEdge> controlEdges =
        [
            // Amount 0.5 maps the unit signal onto the 0..2 amount range 1:1, so values[0].X is the node output.
            new ControlEdge("c_math", "out", "e", "amount", Amount: 0.5f, Bipolar: false),
        ];
        if (wireA)
        {
            nodes.Insert(0, new SceneNode("c_midi", NodeKind.ControlSource, ControlNodeCatalog.MidiInId, true,
                new Dictionary<string, ParamValue> { ["channel"] = 0f, ["controller"] = 74f, ["mode"] = 0f }));
            controlEdges.Add(new ControlEdge("c_midi", "value", "c_math", "a", Amount: 1f, Bipolar: false));
        }
        if (wireB)
        {
            nodes.Insert(0, new SceneNode("c_audio", NodeKind.ControlSource, ControlNodeCatalog.AudioInId, true,
                new Dictionary<string, ParamValue> { ["gain"] = 2f, ["smooth"] = 0f }));
            controlEdges.Add(new ControlEdge("c_audio", "level", "c_math", "b", Amount: 1f, Bipolar: false));
        }

        SceneGraph graph = SceneGraph.Create(nodes, [SceneFixtures.Edge("e", "out")], controlEdges);
        ControlGraphEvaluator evaluator = new(clock)
        {
            Input = new FakeProbe { Controller = controller, Bands = bands ?? [] },
        };
        evaluator.Compile(graph, [effect]);

        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        FrameContext ctx = new(1, 1.0 / 60.0);
        layout.Resolve(null, in ctx, values);
        evaluator.ModulateVideoNode(nodes.Count - 2, layout, values, in ctx);
        Assert.True(evaluator.TryGetPrimaryOutput("c_math", out float outValue));

        return (outValue, values);
    }
}
