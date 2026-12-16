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
        Assert.True(evaluator.TryGetPrimaryOutput("c_audio", out float audioLevel));
        Assert.Equal(0.5f, audioLevel, 2); // level slot (0.5), not gain marker slot (2.0)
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

    [Fact]
    public void ValueNode_OutputsConfiguredConstantAndMutesWhenBypassed()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_val", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = 1.75f }),
                SceneFixtures.Output("out"),
            ],
            [],
            []);

        ControlGraphEvaluator evaluator = new(clock);
        evaluator.Compile(graph, []);
        evaluator.Evaluate(new FrameContext(1, 0.1));
        Assert.True(evaluator.TryGetPrimaryOutput("c_val", out float value));
        Assert.Equal(1.75f, value, 4);

        SceneGraph bypassed = ReplaceNode(graph, graph.Nodes[0] with { Enabled = false });
        evaluator.UpdateNodeParams(bypassed);
        evaluator.Evaluate(new FrameContext(2, 0.2));
        Assert.True(evaluator.TryGetPrimaryOutput("c_val", out float muted));
        Assert.Equal(0f, muted, 4);
    }

    [Fact]
    public void BeatNode_EmitsDividedBeatTriggerAndPhasesFromTransport()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time, bpm: 120.0); // 1 beat = 0.5 s, 1 bar (4 beats) = 2.0 s
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_beat", NodeKind.ControlSource, ControlNodeCatalog.BeatId, true,
                    new Dictionary<string, ParamValue> { ["divider"] = 3f, ["offset"] = 0f }), // period = 2 beats = 1.0 s
                SceneFixtures.Output("out"),
            ],
            [],
            []);

        ControlGraphEvaluator evaluator = new(clock);
        evaluator.Compile(graph, []);
        Dictionary<string, float> ports = new();

        // Frame 1 at t=0.25s (0.5 beats): beatPhase=0.25, barPhase=0.125, no trigger on initial seed
        time.Advance(TimeSpan.FromSeconds(0.25));
        clock.Poll();
        evaluator.Evaluate(new FrameContext(1, 0.25));
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(0f, ports["c_beat/beat"], 4);
        Assert.Equal(0.25f, ports["c_beat/beatPhase"], 3);
        Assert.Equal(0.125f, ports["c_beat/barPhase"], 3);

        // Frame 2 at t=0.75s (1.5 beats): still tick 0 -> beatPhase=0.75, no trigger
        time.Advance(TimeSpan.FromSeconds(0.50));
        clock.Poll();
        evaluator.Evaluate(new FrameContext(2, 0.75));
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(0f, ports["c_beat/beat"], 4);
        Assert.Equal(0.75f, ports["c_beat/beatPhase"], 3);

        // Frame 3 at t=1.10s (2.2 beats): crossed 2-beat boundary -> 1-frame trigger pulse, beatPhase=0.1
        time.Advance(TimeSpan.FromSeconds(0.35));
        clock.Poll();
        evaluator.Evaluate(new FrameContext(3, 1.10));
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(1f, ports["c_beat/beat"], 4);
        Assert.Equal(0.1f, ports["c_beat/beatPhase"], 2);
        Assert.Equal(0.55f, ports["c_beat/barPhase"], 2);
    }

    [Fact]
    public void SmoothNode_FollowsAttackReleaseAndPassesThroughOnBypass()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_midi", NodeKind.ControlSource, ControlNodeCatalog.MidiInId, true,
                    new Dictionary<string, ParamValue> { ["channel"] = 0f, ["controller"] = 74f, ["mode"] = 0f, ["softTakeover"] = 0f }),
                new SceneNode("c_smooth", NodeKind.ControlProcessor, ControlNodeCatalog.SmoothId, true,
                    new Dictionary<string, ParamValue> { ["attackMs"] = 50f, ["releaseMs"] = 500f }),
                SceneFixtures.Output("out"),
            ],
            [],
            [
                new ControlEdge("c_midi", "value", "c_smooth", "in", Amount: 1f, Bipolar: false),
            ]);

        ControlGraphEvaluator evaluator = new(clock);
        FakeProbe probe = new() { Controller = 0.2f };
        evaluator.Input = probe;
        evaluator.Compile(graph, []);

        // First sample snaps directly without jumping from 0.
        evaluator.Evaluate(new FrameContext(1, 0.0));
        Assert.True(evaluator.TryGetPrimaryOutput("c_smooth", out float initial));
        Assert.Equal(0.2f, initial, 4);

        // Fast attack (50ms) moves most of the way over 0.1s.
        probe.Controller = 1.0f;
        evaluator.Evaluate(new FrameContext(2, 0.1));
        Assert.True(evaluator.TryGetPrimaryOutput("c_smooth", out float afterAttack));
        Assert.InRange(afterAttack, 0.7f, 0.99f);

        // Slow release (500ms) decays more slowly over 0.1s than attack did.
        probe.Controller = 0.0f;
        evaluator.Evaluate(new FrameContext(3, 0.2));
        Assert.True(evaluator.TryGetPrimaryOutput("c_smooth", out float afterRelease));
        Assert.True(afterRelease > 0.6f, $"Release decayed too fast: {afterRelease}");

        // Bypass passes input directly.
        SceneGraph bypassed = ReplaceNode(graph, graph.Nodes[1] with { Enabled = false });
        evaluator.UpdateNodeParams(bypassed);
        probe.Controller = 0.42f;
        evaluator.Evaluate(new FrameContext(4, 0.3));
        Assert.True(evaluator.TryGetPrimaryOutput("c_smooth", out float passthrough));
        Assert.Equal(0.42f, passthrough, 4);
    }

    [Fact]
    public void GateNode_AppliesHysteresisRisingTriggerAndInvert()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_midi", NodeKind.ControlSource, ControlNodeCatalog.MidiInId, true,
                    new Dictionary<string, ParamValue> { ["channel"] = 0f, ["controller"] = 74f, ["mode"] = 0f, ["softTakeover"] = 0f }),
                new SceneNode("c_gate", NodeKind.ControlProcessor, ControlNodeCatalog.GateId, true,
                    new Dictionary<string, ParamValue> { ["threshold"] = 0.5f, ["hysteresis"] = 0.2f, ["invert"] = 0f }),
                SceneFixtures.Output("out"),
            ],
            [],
            [
                new ControlEdge("c_midi", "value", "c_gate", "in", Amount: 1f, Bipolar: false),
            ]);

        ControlGraphEvaluator evaluator = new(clock);
        FakeProbe probe = new() { Controller = 0.55f }; // high = 0.6, low = 0.4 -> stays closed
        evaluator.Input = probe;
        evaluator.Compile(graph, []);
        Dictionary<string, float> ports = new();

        evaluator.Evaluate(new FrameContext(1, 0.0));
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(0f, ports["c_gate/gate"]);
        Assert.Equal(0f, ports["c_gate/trigger"]);

        // Cross upper bound (0.65 >= 0.6) -> gate opens & trigger pulses for 1 frame.
        probe.Controller = 0.65f;
        evaluator.Evaluate(new FrameContext(2, 0.1));
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(1f, ports["c_gate/gate"]);
        Assert.Equal(1f, ports["c_gate/trigger"]);

        // Drop into deadband (0.45 >= 0.4) -> gate stays open, trigger returns to 0.
        probe.Controller = 0.45f;
        evaluator.Evaluate(new FrameContext(3, 0.2));
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(1f, ports["c_gate/gate"]);
        Assert.Equal(0f, ports["c_gate/trigger"]);

        // Drop below lower bound (0.35 < 0.4) -> gate closes.
        probe.Controller = 0.35f;
        evaluator.Evaluate(new FrameContext(4, 0.3));
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(0f, ports["c_gate/gate"]);

        // Invert flips open/closed polarity.
        SceneGraph inverted = ReplaceNode(graph, graph.Nodes[1] with
        {
            Params = new Dictionary<string, ParamValue> { ["threshold"] = 0.5f, ["hysteresis"] = 0.2f, ["invert"] = 1f },
        });
        evaluator.UpdateNodeParams(inverted);
        evaluator.Evaluate(new FrameContext(5, 0.4));
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(1f, ports["c_gate/gate"]);
    }

    [Fact]
    public void SwitchNode_RoutesABInGateAndToggleModesAndPassesAOnBypass()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_a", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = 0.2f }),
                new SceneNode("c_b", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = 0.9f }),
                new SceneNode("c_sel", NodeKind.ControlSource, ControlNodeCatalog.MidiInId, true,
                    new Dictionary<string, ParamValue> { ["channel"] = 0f, ["controller"] = 74f, ["mode"] = 0f, ["softTakeover"] = 0f }),
                new SceneNode("c_sw", NodeKind.ControlProcessor, ControlNodeCatalog.SwitchId, true,
                    new Dictionary<string, ParamValue> { ["mode"] = 0f, ["state"] = 0f }),
                SceneFixtures.Output("out"),
            ],
            [],
            [
                new ControlEdge("c_a", "out", "c_sw", "a", Amount: 1f, Bipolar: false),
                new ControlEdge("c_b", "out", "c_sw", "b", Amount: 1f, Bipolar: false),
                new ControlEdge("c_sel", "value", "c_sw", "select", Amount: 1f, Bipolar: false),
            ]);

        ControlGraphEvaluator evaluator = new(clock);
        FakeProbe probe = new() { Controller = 0.1f };
        evaluator.Input = probe;
        evaluator.Compile(graph, []);

        // Gate mode: sel < 0.5 selects A (0.2), sel >= 0.5 selects B (0.9).
        evaluator.Evaluate(new FrameContext(1, 0.0));
        Assert.True(evaluator.TryGetPrimaryOutput("c_sw", out float selA));
        Assert.Equal(0.2f, selA, 4);

        probe.Controller = 0.8f;
        evaluator.Evaluate(new FrameContext(2, 0.1));
        Assert.True(evaluator.TryGetPrimaryOutput("c_sw", out float selB));
        Assert.Equal(0.9f, selB, 4);

        // Toggle mode: rising edge flips A -> B, stays B when select returns low, flips back on next rising edge.
        SceneGraph toggleGraph = ReplaceNode(graph, graph.Nodes[3] with
        {
            Params = new Dictionary<string, ParamValue> { ["mode"] = 1f, ["state"] = 0f },
        });
        evaluator.Compile(toggleGraph, []);
        probe.Controller = 0f;
        evaluator.Evaluate(new FrameContext(3, 0.2));
        Assert.True(evaluator.TryGetPrimaryOutput("c_sw", out float t0));
        Assert.Equal(0.2f, t0, 4);

        probe.Controller = 1f;
        evaluator.Evaluate(new FrameContext(4, 0.3));
        Assert.True(evaluator.TryGetPrimaryOutput("c_sw", out float t1));
        Assert.Equal(0.9f, t1, 4);

        probe.Controller = 0f;
        evaluator.Evaluate(new FrameContext(5, 0.4));
        Assert.True(evaluator.TryGetPrimaryOutput("c_sw", out float t2));
        Assert.Equal(0.9f, t2, 4);

        probe.Controller = 1f;
        evaluator.Evaluate(new FrameContext(6, 0.5));
        Assert.True(evaluator.TryGetPrimaryOutput("c_sw", out float t3));
        Assert.Equal(0.2f, t3, 4);

        // Bypass passes input A through even when B was active.
        probe.Controller = 0f;
        evaluator.Evaluate(new FrameContext(7, 0.6));
        probe.Controller = 1f;
        evaluator.Evaluate(new FrameContext(8, 0.7)); // now latched to B (0.9)
        SceneGraph bypassed = ReplaceNode(toggleGraph, toggleGraph.Nodes[3] with { Enabled = false });
        evaluator.UpdateNodeParams(bypassed);
        evaluator.Evaluate(new FrameContext(9, 0.8));
        Assert.True(evaluator.TryGetPrimaryOutput("c_sw", out float bypassOut));
        Assert.Equal(0.2f, bypassOut, 4);
    }

    private static SceneGraph ReplaceNode(SceneGraph graph, SceneNode updated)
    {
        SceneNode[] nodes = graph.Nodes.ToArray();
        for (int i = 0; i < nodes.Length; i++)
        {
            if (string.Equals(nodes[i].InstanceId, updated.InstanceId, StringComparison.Ordinal))
            {
                nodes[i] = updated;
                break;
            }
        }
        return SceneGraph.Create(nodes, graph.Edges.ToArray(), graph.ControlEdges.ToArray());
    }

    [Fact]
    public void CombineNode_ExecutesDynamicStepStackInOrderAndSupportsStepAndNodeBypass()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_1", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = 0.6f }),
                new SceneNode("c_2", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = 0.4f }),
                new SceneNode("c_comb", NodeKind.ControlProcessor, ControlNodeCatalog.CombineId, true,
                    new Dictionary<string, ParamValue>
                    {
                        ["op"] = 0f, // Sum -> 0.6 + 0.4 = 1.0
                        ["stepCount"] = 3f,
                        ["step0"] = new ParamValue((float)CombineStepOp.Multiply, 0.5f, 0f, 1f), // 1.0 * 0.5 = 0.5
                        ["step1"] = new ParamValue((float)CombineStepOp.Add, 0.35f, 0f, 1f),     // 0.5 + 0.35 = 0.85
                        ["step2"] = new ParamValue((float)CombineStepOp.Clamp, 0f, 0.8f, 1f),    // clamp(0.85, 0, 0.8) = 0.8
                    }),
                SceneFixtures.Output("out"),
            ],
            [],
            [
                new ControlEdge("c_1", "out", "c_comb", "in0", Amount: 1f, Bipolar: false),
                new ControlEdge("c_2", "out", "c_comb", "in1", Amount: 1f, Bipolar: false),
            ]);

        ControlGraphEvaluator evaluator = new(clock);
        evaluator.Compile(graph, []);
        Dictionary<string, float> ports = new();

        evaluator.Evaluate(new FrameContext(1, 0.0));
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(0.8f, ports["c_comb/out"], 4);
        Assert.Equal(1f, ports["c_comb/gate"], 4);

        // Disable step2 (Clamp) and add Invert step3 -> 1 - 0.85 = 0.15 (< 0.5 -> gate=0).
        SceneGraph withInvert = ReplaceNode(graph, graph.Nodes[2] with
        {
            Params = new Dictionary<string, ParamValue>
            {
                ["op"] = 0f,
                ["stepCount"] = 4f,
                ["step0"] = new ParamValue((float)CombineStepOp.Multiply, 0.5f, 0f, 1f),
                ["step1"] = new ParamValue((float)CombineStepOp.Add, 0.35f, 0f, 1f),
                ["step2"] = new ParamValue((float)CombineStepOp.Clamp, 0f, 0.8f, 0f), // bypassed
                ["step3"] = new ParamValue((float)CombineStepOp.Invert, 0f, 0f, 1f),
            },
        });
        evaluator.UpdateNodeParams(withInvert);
        evaluator.Evaluate(new FrameContext(2, 0.1));
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(0.15f, ports["c_comb/out"], 4);
        Assert.Equal(0f, ports["c_comb/gate"], 4);

        // Zero steps passes combined input (Average: (0.6 + 0.4)/2 = 0.5) directly.
        SceneGraph noSteps = ReplaceNode(graph, graph.Nodes[2] with
        {
            Params = new Dictionary<string, ParamValue>
            {
                ["op"] = 1f, // Average
                ["stepCount"] = 0f,
            },
        });
        evaluator.UpdateNodeParams(noSteps);
        evaluator.Evaluate(new FrameContext(3, 0.2));
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(0.5f, ports["c_comb/out"], 4);
        Assert.Equal(1f, ports["c_comb/gate"], 4);

        // Node bypass passes in0 (0.6) directly and clears gate.
        SceneGraph bypassed = ReplaceNode(noSteps, noSteps.Nodes[2] with { Enabled = false });
        evaluator.UpdateNodeParams(bypassed);
        evaluator.Evaluate(new FrameContext(4, 0.3));
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(0.6f, ports["c_comb/out"], 4);
        Assert.False(ports.ContainsKey("c_comb/gate"));
    }

    [Fact]
    public void SourceNodeAudioOutputs_FeedAudioReactAndEffectParams()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.a", parameters:
        [
            new EffectParam("amount", ParamType.Float, "Amount", 0f, 0f, 1f),
            new EffectParam("mix", ParamType.Float, "Mix", 0f, 0f, 1f),
        ]);
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.file:clip.mp4"),
                new SceneNode("c_react", NodeKind.ControlProcessor, ControlNodeCatalog.AudioReactId, true,
                    new Dictionary<string, ParamValue>
                    {
                        ["band"] = 2f,
                        ["threshold"] = 0.2f,
                        ["attackMs"] = 1f,
                        ["releaseMs"] = 50f,
                    }),
                SceneFixtures.Effect("e", "fx.a"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")],
            [
                new ControlEdge("s", "spectrum", "c_react", "spectrum", Amount: 1f, Bipolar: false),
                new ControlEdge("c_react", "envelope", "e", "amount", Amount: 1f, Bipolar: false),
                new ControlEdge("s", "level", "e", "mix", Amount: 1f, Bipolar: false),
            ]);

        ControlGraphEvaluator evaluator = new(clock);
        FakeProbe probe = new() { Bands = [0.2f, 0.2f, 0.8f, 0.8f, 0.8f] };
        evaluator.Input = probe;
        evaluator.Compile(graph, [effect]);

        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        FrameContext f1 = new(1, 0.1);
        layout.Resolve(null, in f1, values);
        evaluator.ModulateVideoNode(2, layout, values, in f1);

        Assert.True(values[0].X > 0.5f);
        Assert.True(values[1].X > 0.05f);

        Dictionary<string, float> ports = new();
        evaluator.SnapshotPortOutputs(ports);
        Assert.True(ports.ContainsKey("s/level"));
        Assert.True(ports["s/level"] > 0.05f);
    }

    [Fact]
    public void AudioReact_Unwired_DoesNotFallbackToGlobalSystemAudio()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("amount", ParamType.Float, "Amount", 0f, 0f, 1f)]);
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_react", NodeKind.ControlProcessor, ControlNodeCatalog.AudioReactId, true,
                    new Dictionary<string, ParamValue> { ["band"] = 2f, ["threshold"] = 0.05f }),
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.a"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")],
            [
                new ControlEdge("c_react", "envelope", "e", "amount", Amount: 1f, Bipolar: false),
            ]);

        ControlGraphEvaluator evaluator = new(clock)
        {
            Input = new FakeProbe { Bands = [0.9f, 0.9f, 0.9f, 0.9f, 0.9f] },
        };
        evaluator.Compile(graph, [effect]);

        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        FrameContext f1 = new(1, 0.1);
        layout.Resolve(null, in f1, values);
        evaluator.ModulateVideoNode(2, layout, values, in f1);

        Assert.Equal(0f, values[0].X);
        Assert.True(evaluator.TryGetPrimaryOutput("c_react", out float level));
        Assert.Equal(0f, level);
    }

    [Fact]
    public void AudioExtract_IsolatesVideoSourceFromSystemLoopback_ZeroAlloc()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("amount", ParamType.Float, "Amount", 0f, 0f, 1f)]);
        string fileKey = AudioStreamKey.ForVideoFile("clip.mp4");
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.file:clip.mp4"),
                new SceneNode("c_ext", NodeKind.ControlProcessor, ControlNodeCatalog.AudioExtractId, true,
                    new Dictionary<string, ParamValue> { ["sourceMode"] = 0f, ["gain"] = 1f, ["smooth"] = 0f }),
                new SceneNode("c_react", NodeKind.ControlProcessor, ControlNodeCatalog.AudioReactId, true,
                    new Dictionary<string, ParamValue> { ["band"] = 2f, ["threshold"] = 0.1f, ["attackMs"] = 1f, ["releaseMs"] = 50f }),
                SceneFixtures.Effect("e", "fx.a"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")],
            [
                ControlEdge.ForPort("s", "spectrum", "c_ext", "spectrum"),
                ControlEdge.ForPort("c_ext", "spectrum", "c_react", "spectrum"),
                new ControlEdge("c_react", "envelope", "e", "amount", Amount: 1f, Bipolar: false),
            ]);

        FakeProbe probe = new() { StrictStreams = true };
        probe.StreamBands[AudioStreamKey.DefaultLoopback] = [0.95f, 0.95f, 0.95f, 0.95f, 0.95f];
        // Video stream starts silent -> even with loud system loopback, AudioReact must stay silent.
        ControlGraphEvaluator evaluator = new(clock) { Input = probe };
        evaluator.Compile(graph, [effect]);

        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        FrameContext f1 = new(1, 0.1);
        layout.Resolve(null, in f1, values);
        evaluator.ModulateVideoNode(3, layout, values, in f1);
        Assert.Equal(0f, values[0].X);

        // Now publish audio on the video file's stream key and verify zero-alloc propagation.
        probe.StreamBands[fileKey] = [0.1f, 0.1f, 0.8f, 0.8f, 0.8f];
        FrameContext warm = new(2, 0.2);
        layout.Resolve(null, in warm, values);
        evaluator.ModulateVideoNode(3, layout, values, in warm);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int frame = 3; frame <= 10; frame++)
        {
            FrameContext ctx = new(frame, frame * 0.1);
            layout.Resolve(null, in ctx, values);
            evaluator.ModulateVideoNode(3, layout, values, in ctx);
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, allocAfter - allocBefore);
        Assert.True(values[0].X > 0.5f);

        // Telemetry must snapshot audio level (slot 1), not constant gain marker (slot 0), for AudioExtract/AudioIn.
        Assert.True(evaluator.TryGetPrimaryOutput("c_ext", out float extLevel));
        Assert.InRange(extLevel, 0.35f, 0.65f);
        Assert.True(evaluator.TryGetPrimaryOutput("c_react", out float reactLevel));
        Assert.True(reactLevel > 0.5f);
    }

    [Fact]
    public void AudioExtract_FromVideoLoopAndProcessModes_IsolateByKeyAndDeck()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("amount", ParamType.Float, "Amount", 0f, 0f, 1f)]);
        FakeEffect videoLoop = new(AssetPathKey.VideoLoopEffectId);
        string loopKey = AudioStreamKey.ForVideoLoop("B", "v_loop", "beat.mp4");
        string procKey = AudioStreamKey.ForProcess("Chrome.exe");

        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("v_loop", NodeKind.Effect, AssetPathKey.VideoLoopEffectId, true, SceneNode.EmptyParams,
                    Assets: new Dictionary<string, string> { [AssetPathKey.PathParamId] = "beat.mp4" }),
                new SceneNode("c_ext_node", NodeKind.ControlProcessor, ControlNodeCatalog.AudioExtractId, true,
                    new Dictionary<string, ParamValue> { ["sourceMode"] = 0f, ["gain"] = 1f, ["smooth"] = 0f }),
                new SceneNode("c_ext_proc", NodeKind.ControlProcessor, ControlNodeCatalog.AudioExtractId, true,
                    new Dictionary<string, ParamValue> { ["sourceMode"] = 2f, ["gain"] = 1f, ["smooth"] = 0f },
                    Assets: new Dictionary<string, string> { [AudioStreamKey.TargetAssetKey] = "Chrome.exe" }),
                new SceneNode("c_ext_unwired_proc", NodeKind.ControlProcessor, ControlNodeCatalog.AudioExtractId, true,
                    new Dictionary<string, ParamValue> { ["sourceMode"] = 2f, ["gain"] = 1f, ["smooth"] = 0f }),
                SceneFixtures.Effect("e", "fx.a"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("v_loop", "e"), SceneFixtures.Edge("e", "out")],
            [
                ControlEdge.ForPort("v_loop", "spectrum", "c_ext_node", "spectrum"),
                new ControlEdge("c_ext_node", "level", "e", "amount", Amount: 1f, Bipolar: false),
            ]);

        FakeProbe probe = new() { StrictStreams = true };
        probe.StreamBands[loopKey] = [0.6f, 0.6f];
        probe.StreamBands[procKey] = [0.4f, 0.4f];

        ControlGraphEvaluator evaluator = new(clock, "B") { Input = probe };
        evaluator.Compile(graph, [videoLoop, effect]);

        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        FrameContext ctx = new(1, 0.1);
        layout.Resolve(null, in ctx, values);
        evaluator.ModulateVideoNode(4, layout, values, in ctx);

        Assert.Equal(0.6f, values[0].X, 3);
        Dictionary<string, float> ports = new();
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(0.4f, ports["c_ext_proc/level"], 3);
        Assert.False(ports.ContainsKey("c_ext_unwired_proc/level"));
    }

    [Fact]
    public void RerouteChainAndInvert_EvaluateCorrectlyWithZeroAllocations()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("amount", ParamType.Float, "Amount", 0f, 0f, 1f)]);

        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_val", NodeKind.ControlSource, ControlNodeCatalog.ValueId, true,
                    new Dictionary<string, ParamValue> { ["value"] = 0.25f }),
                new SceneNode("r1", NodeKind.Reroute, SceneGraph.RerouteEffectId, true, SceneNode.EmptyParams),
                new SceneNode("r2", NodeKind.Reroute, SceneGraph.RerouteEffectId, true, SceneNode.EmptyParams),
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.a"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")],
            [
                ControlEdge.ForPort("c_val", "out", "r1", SceneGraph.RerouteInputPortId),
                ControlEdge.ForPort("r1", SceneGraph.RerouteOutputPortId, "r2", SceneGraph.RerouteInputPortId),
                new ControlEdge("r2", SceneGraph.RerouteOutputPortId, "e", "amount",
                    Amount: 1f, Offset: 0f, RangeMin: 0f, RangeMax: 1f, Bipolar: false, Invert: true),
            ]);

        ControlGraphEvaluator evaluator = new(clock);
        evaluator.Compile(graph, [effect]);

        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        FrameContext warm = new(1, 0.1);
        layout.Resolve(null, in warm, values);
        evaluator.ModulateVideoNode(4, layout, values, in warm);
        // value=0.25 inverted -> 0.75
        Assert.Equal(0.75f, values[0].X, 4);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int frame = 2; frame <= 10; frame++)
        {
            FrameContext ctx = new(frame, frame * 0.1);
            layout.Resolve(null, in ctx, values);
            evaluator.ModulateVideoNode(4, layout, values, in ctx);
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, allocAfter - allocBefore);
    }

    [Fact]
    public void AudioReact_OsMode_ReadsOwnStreamAndEmitsLevelAndHysteresisGateWithoutWire()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("amount", ParamType.Float, "Amount", 0f, 0f, 1f)]);
        string ownKey = AudioStreamKey.ForLoopback("spk-1");
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_react", NodeKind.ControlProcessor, ControlNodeCatalog.AudioReactId, true,
                    new Dictionary<string, ParamValue>
                    {
                        ["band"] = 2f,
                        ["threshold"] = 0.2f,
                        ["attackMs"] = 1f,
                        ["releaseMs"] = 50f,
                        ["sourceMode"] = 1f, // Loopback
                        ["gain"] = 1f,
                    },
                    Assets: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [AudioStreamKey.TargetAssetKey] = "spk-1",
                    }),
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.a"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")],
            [
                new ControlEdge("c_react", "envelope", "e", "amount", Amount: 1f, Bipolar: false),
            ]);

        FakeProbe probe = new() { StrictStreams = true };
        probe.StreamBands[AudioStreamKey.DefaultLoopback] = [0f, 0f, 0.95f, 0.95f, 0.95f]; // global must be ignored
        probe.StreamBands[ownKey] = [0f, 0f, 0.8f, 0.8f, 0.8f];
        ControlGraphEvaluator evaluator = new(clock) { Input = probe };
        evaluator.Compile(graph, [effect]);

        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        FrameContext f1 = new(1, 0.1);
        layout.Resolve(null, in f1, values);
        evaluator.ModulateVideoNode(2, layout, values, in f1);

        Dictionary<string, float> ports = new();
        evaluator.SnapshotPortOutputs(ports);
        Assert.InRange(ports["c_react/envelope"], 0.7f, 0.78f);
        Assert.Equal(1f, ports["c_react/trigger"], 4);
        Assert.Equal(0.8f, ports["c_react/level"], 4);
        Assert.Equal(1f, ports["c_react/gate"], 4);

        // Hysteresis: stays latched above 85% of threshold, releases below it.
        probe.StreamBands[ownKey] = [0f, 0f, 0.18f, 0.18f, 0.18f];
        evaluator.Evaluate(new FrameContext(2, 0.2));
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(1f, ports["c_react/gate"], 4);
        Assert.Equal(0f, ports["c_react/trigger"], 4);

        probe.StreamBands[ownKey] = [0f, 0f, 0.15f, 0.15f, 0.15f];
        evaluator.Evaluate(new FrameContext(3, 0.3));
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(0f, ports["c_react/gate"], 4);

        // Steady-state evaluation allocates nothing.
        probe.StreamBands[ownKey] = [0f, 0f, 0.8f, 0.8f, 0.8f];
        evaluator.Evaluate(new FrameContext(4, 0.4));
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int frame = 5; frame <= 15; frame++)
            evaluator.Evaluate(new FrameContext(frame, frame * 0.1));
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, allocAfter - allocBefore);
    }

    [Fact]
    public void AudioReact_UpdateNodeParams_SwitchesSourceModeToOwnOsStreamWithoutRecompile()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("amount", ParamType.Float, "Amount", 0f, 0f, 1f)]);
        string ownKey = AudioStreamKey.ForLoopback("spk-2");
        var assets = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [AudioStreamKey.TargetAssetKey] = "spk-2",
        };
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_react", NodeKind.ControlProcessor, ControlNodeCatalog.AudioReactId, true,
                    new Dictionary<string, ParamValue> { ["sourceMode"] = 0f, ["threshold"] = 0.1f, ["attackMs"] = 1f, ["releaseMs"] = 50f },
                    Assets: assets),
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.a"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")],
            [
                new ControlEdge("c_react", "envelope", "e", "amount", Amount: 1f, Bipolar: false),
            ]);

        FakeProbe probe = new() { StrictStreams = true };
        probe.StreamBands[ownKey] = [0.5f, 0.5f, 0.5f, 0.5f, 0.5f];
        ControlGraphEvaluator evaluator = new(clock) { Input = probe };
        evaluator.Compile(graph, [effect]);
        evaluator.Evaluate(new FrameContext(1, 0.1));
        Assert.False(evaluator.TryGetPrimaryOutput("c_react", out float before) && before > 0f);

        SceneGraph switched = ReplaceNode(graph, graph.Nodes[0] with
        {
            Params = new Dictionary<string, ParamValue>
            {
                ["sourceMode"] = 1f,
                ["threshold"] = 0.1f,
                ["attackMs"] = 1f,
                ["releaseMs"] = 50f,
            },
        });
        Assert.True(evaluator.UpdateNodeParams(switched));
        evaluator.Evaluate(new FrameContext(2, 0.2));
        Assert.True(evaluator.TryGetPrimaryOutput("c_react", out float after));
        Assert.True(after > 0.3f, $"Expected own loopback stream after source switch, got {after}");
    }

    [Fact]
    public void AudioFileNode_FeedsAudioReactAndProvidesLevelAndSpectrum()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        const string path = @"C:\media\track.mp3";
        string fileKey = AudioStreamKey.ForAudioFile("A", "c_file", path);
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("amount", ParamType.Float, "Amount", 0f, 0f, 1f)]);
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_file", NodeKind.ControlSource, ControlNodeCatalog.AudioFileId, true,
                    new Dictionary<string, ParamValue>
                    {
                        ["play"] = 1f,
                        ["loop"] = 1f,
                        ["volume"] = 1f,
                        ["startSec"] = 0f,
                    },
                    Assets: new Dictionary<string, string>(StringComparer.Ordinal) { [AssetPathKey.PathParamId] = path }),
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
                ControlEdge.ForPort("c_file", "spectrum", "c_react", "spectrum"),
                new ControlEdge("c_react", "envelope", "e", "amount", Amount: 1f, Bipolar: false),
            ]);

        FakeProbe probe = new() { StrictStreams = true };
        probe.StreamBands[fileKey] = [0.5f, 0.5f, 0.5f, 0.5f, 0.5f];
        ControlGraphEvaluator evaluator = new(clock) { Input = probe };
        evaluator.Compile(graph, [effect]);

        ParamLayout layout = new(effect.Params);
        ParamValue[] values = layout.CreateBuffer();
        FrameContext f1 = new(1, 0.1);
        layout.Resolve(null, in f1, values);
        evaluator.ModulateVideoNode(3, layout, values, in f1);

        Dictionary<string, float> ports = new();
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(1f, ports["c_file/spectrum"], 4);
        Assert.InRange(ports["c_file/level"], 0.3f, 0.45f); // first frame dt=1/60: 0.5 * (1 - 0.25) = 0.375
        Assert.Equal(0.5f, ports["c_react/level"], 4);
        Assert.Equal(1f, ports["c_react/gate"], 4);
        Assert.InRange(ports["c_react/envelope"], 0.3f, 0.45f);
        Assert.True(values[0].X > 0.3f);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int frame = 2; frame <= 12; frame++)
            evaluator.Evaluate(new FrameContext(frame, frame * 0.1));
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, allocAfter - allocBefore);

        evaluator.SnapshotPortOutputs(ports);
        Assert.InRange(ports["c_file/level"], 0.49f, 0.51f);
    }

    [Fact]
    public void BeatReact_AutoFollowsWiredStreamAndEmitsBeatPulsePhaseTempoConfidence()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        const string clip = "clip.mp4";
        string videoKey = AudioStreamKey.ForVideoFile(clip);
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("amount", ParamType.Float, "Amount", 0f, 0f, 1f)]);
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.file:" + clip),
                new SceneNode("c_beat", NodeKind.ControlProcessor, ControlNodeCatalog.BeatReactId, true,
                    new Dictionary<string, ParamValue> { ["sourceMode"] = 0f, ["sensitivity"] = 0.6f }),
                SceneFixtures.Effect("e", "fx.a"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")],
            [
                ControlEdge.ForPort("s", "spectrum", "c_beat", "spectrum"),
            ]);

        FakeProbe probe = new() { StrictStreams = true };
        probe.StreamBeats[videoKey] = new BeatSnapshot(Pulse: 0.8f, Phase: 0.25f, Tempo: 0.5f, Confidence: 0.75f, BeatCount: 1, Strength: 0.8f);
        ControlGraphEvaluator evaluator = new(clock) { Input = probe };
        evaluator.Compile(graph, [effect]);

        evaluator.Evaluate(new FrameContext(1, 0.1));
        Dictionary<string, float> ports = new();
        evaluator.SnapshotPortOutputs(ports);
        Assert.True(ports.ContainsKey("c_beat/beat"));
        Assert.Equal(0f, ports["c_beat/beat"], 4); // first observation only sets the baseline
        Assert.Equal(0.8f, ports["c_beat/pulse"], 4);
        Assert.Equal(0.25f, ports["c_beat/phase"], 4);
        Assert.Equal(0.5f, ports["c_beat/tempo"], 4);
        Assert.Equal(0.75f, ports["c_beat/confidence"], 4);

        probe.StreamBeats[videoKey] = new BeatSnapshot(1f, 0f, 0.5f, 0.8f, BeatCount: 2, Strength: 0.8f);
        evaluator.Evaluate(new FrameContext(2, 0.2));
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(1f, ports["c_beat/beat"], 4);
        Assert.Equal(1f, ports["c_beat/pulse"], 4);

        // Weak hit is rejected by sensitivity; beat trigger stays 0 and pulse masked.
        probe.StreamBeats[videoKey] = new BeatSnapshot(0.9f, 0.1f, 0.5f, 0.8f, BeatCount: 3, Strength: 0.1f);
        evaluator.Evaluate(new FrameContext(3, 0.3));
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(0f, ports["c_beat/beat"], 4);
        Assert.Equal(0f, ports["c_beat/pulse"], 4);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int frame = 4; frame <= 14; frame++)
            evaluator.Evaluate(new FrameContext(frame, frame * 0.1));
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, allocAfter - allocBefore);
    }

    [Fact]
    public void BeatReact_DefaultAutoFallsBackToLoopbackWhenUnwired_AndFromNodeStaysSilent()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("amount", ParamType.Float, "Amount", 0f, 0f, 1f)]);
        SceneGraph graph = SceneGraph.Create(
            [
                new SceneNode("c_auto", NodeKind.ControlProcessor, ControlNodeCatalog.BeatReactId, true,
                    new Dictionary<string, ParamValue> { ["sourceMode"] = 0f, ["sensitivity"] = 0.5f }),
                new SceneNode("c_from", NodeKind.ControlProcessor, ControlNodeCatalog.BeatReactId, true,
                    new Dictionary<string, ParamValue> { ["sourceMode"] = 4f, ["sensitivity"] = 0.5f }),
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.a"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")],
            []);

        FakeProbe probe = new() { StrictStreams = true };
        probe.StreamBeats[AudioStreamKey.DefaultLoopback] =
            new BeatSnapshot(0.6f, 0.5f, 0.75f, 0.9f, BeatCount: 4, Strength: 0.7f);
        ControlGraphEvaluator evaluator = new(clock) { Input = probe };
        evaluator.Compile(graph, [effect]);
        evaluator.Evaluate(new FrameContext(1, 0.1));

        Dictionary<string, float> ports = new();
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(0.6f, ports["c_auto/pulse"], 4);
        Assert.Equal(0.5f, ports["c_auto/phase"], 4);
        Assert.Equal(0.75f, ports["c_auto/tempo"], 4);
        Assert.Equal(0.9f, ports["c_auto/confidence"], 4);
        Assert.DoesNotContain(ports.Keys, k => k.StartsWith("c_from/", StringComparison.Ordinal));
    }

    [Fact]
    public void AudioReact_RangeMode_RespondsToSelectedFrequencyWindowInsteadOfBandGroup()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("amount", ParamType.Float, "Amount", 0f, 0f, 1f)]);
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                new SceneNode("c_react", NodeKind.ControlProcessor, ControlNodeCatalog.AudioReactId, true,
                    new Dictionary<string, ParamValue>
                    {
                        ["band"] = 2f,
                        ["threshold"] = 0.1f,
                        ["attackMs"] = 1f,
                        ["releaseMs"] = 50f,
                        ["rangeMode"] = 1f,
                        ["freqLow"] = 7f / 12f,
                        ["freqHigh"] = 8f / 12f,
                    }),
                SceneFixtures.Effect("e", "fx.a"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")],
            [
                ControlEdge.ForPort("s", "spectrum", "c_react", "spectrum"),
            ]);

        float[] bands = new float[12];
        Array.Fill(bands, 0.1f);
        bands[7] = 0.9f;
        FakeProbe probe = new() { Bands = bands };
        ControlGraphEvaluator evaluator = new(clock) { Input = probe };
        evaluator.Compile(graph, [effect]);

        evaluator.Evaluate(new FrameContext(1, 0.1));
        Dictionary<string, float> ports = new();
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(0.9f, ports["c_react/level"], 4);
        Assert.Equal(1f, ports["c_react/gate"], 4);

        // Move the window to band 0: the selected band 7 is ignored now.
        bands[7] = 0.1f;
        bands[0] = 0.75f;
        SceneGraph moved = ReplaceNode(graph, graph.Nodes[1] with
        {
            Params = new Dictionary<string, ParamValue>
            {
                ["band"] = 2f,
                ["threshold"] = 0.1f,
                ["attackMs"] = 1f,
                ["releaseMs"] = 50f,
                ["rangeMode"] = 1f,
                ["freqLow"] = 0f,
                ["freqHigh"] = 1f / 12f,
            },
        });
        Assert.True(evaluator.UpdateNodeParams(moved));
        evaluator.Evaluate(new FrameContext(2, 0.2));
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(0.75f, ports["c_react/level"], 4);
    }

    [Fact]
    public void AudioReact_WiredSpectrumCable_OverridesSelectedOsSourceMode()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("amount", ParamType.Float, "Amount", 0f, 0f, 1f)]);
        string videoKey = AudioStreamKey.ForVideoFile("clip.mp4");
        string loopbackKey = AudioStreamKey.ForLoopback("spk-1");
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.file:clip.mp4"),
                new SceneNode("c_react", NodeKind.ControlProcessor, ControlNodeCatalog.AudioReactId, true,
                    new Dictionary<string, ParamValue>
                    {
                        ["band"] = 2f,
                        ["threshold"] = 0.1f,
                        ["attackMs"] = 1f,
                        ["releaseMs"] = 50f,
                        ["sourceMode"] = 1f, // Loopback selected, but a cable is connected
                    },
                    Assets: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [AudioStreamKey.TargetAssetKey] = "spk-1",
                    }),
                SceneFixtures.Effect("e", "fx.a"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")],
            [
                ControlEdge.ForPort("s", "spectrum", "c_react", "spectrum"),
                new ControlEdge("c_react", "envelope", "e", "amount", Amount: 1f, Bipolar: false),
            ]);

        FakeProbe probe = new() { StrictStreams = true };
        probe.StreamBands[videoKey] = [0.1f, 0.1f, 0.8f, 0.8f, 0.8f];
        probe.StreamBands[loopbackKey] = [0.02f, 0.02f, 0.02f, 0.02f, 0.02f];
        ControlGraphEvaluator evaluator = new(clock) { Input = probe };
        evaluator.Compile(graph, [effect]);
        evaluator.Evaluate(new FrameContext(1, 0.1));

        Dictionary<string, float> ports = new();
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(0.8f, ports["c_react/level"], 4);
        Assert.True(ports["c_react/envelope"] > 0.5f);
    }

    [Fact]
    public void BeatReact_WiredSpectrumCable_OverridesSelectedOsSourceMode()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        FakeEffect effect = new("fx.a", parameters: [new EffectParam("amount", ParamType.Float, "Amount", 0f, 0f, 1f)]);
        string videoKey = AudioStreamKey.ForVideoFile("clip.mp4");
        string loopbackKey = AudioStreamKey.ForLoopback("spk-1");
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.file:clip.mp4"),
                new SceneNode("c_beat", NodeKind.ControlProcessor, ControlNodeCatalog.BeatReactId, true,
                    new Dictionary<string, ParamValue>
                    {
                        ["sourceMode"] = 1f, // Loopback selected, but a cable is connected
                        ["sensitivity"] = 0.5f,
                    },
                    Assets: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [AudioStreamKey.TargetAssetKey] = "spk-1",
                    }),
                SceneFixtures.Effect("e", "fx.a"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")],
            [
                ControlEdge.ForPort("s", "spectrum", "c_beat", "spectrum"),
            ]);

        FakeProbe probe = new() { StrictStreams = true };
        probe.StreamBeats[videoKey] = new BeatSnapshot(0.7f, 0.4f, 0.5f, 0.8f, BeatCount: 1, Strength: 0.8f);
        probe.StreamBeats[loopbackKey] = new BeatSnapshot(0.1f, 0.9f, 0.1f, 0.1f, BeatCount: 1, Strength: 0.1f);
        ControlGraphEvaluator evaluator = new(clock) { Input = probe };
        evaluator.Compile(graph, [effect]);
        evaluator.Evaluate(new FrameContext(1, 0.1));

        Dictionary<string, float> ports = new();
        evaluator.SnapshotPortOutputs(ports);
        Assert.Equal(0.7f, ports["c_beat/pulse"], 4);
        Assert.Equal(0.4f, ports["c_beat/phase"], 4);
    }
}
