using System.Runtime.InteropServices;
using Microsoft.Extensions.Time.Testing;
using OpenVJ.Control.Banks;
using OpenVJ.Control.Commands;
using OpenVJ.Control.Midi;
using OpenVJ.Control.Transport;
using OpenVJ.Core.Midi;
using OpenVJ.Core.Scene;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
using OpenVJ.Tests.Scene;
using Xunit;

namespace OpenVJ.Tests.Control;

public sealed class ControlRouterTests
{
    private static readonly IReadOnlyList<IEffect> Catalog = EffectCatalog.CreateAll(new NoOpHost());

    private static SceneGraph SampleGraph() => SceneGraph.Create(
        [
            new SceneNode("n_cam", NodeKind.Source, "src.camera.1", true, SceneNode.EmptyParams),
            new SceneNode("n_rgb", NodeKind.Effect, "fx.rgb_shift", true,
                new Dictionary<string, ParamValue>(StringComparer.Ordinal) { ["amount"] = ParamValue.Of(0.025f) }),
            new SceneNode("n_out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
        ],
        [
            new SceneEdge("n_cam", "n_rgb", 0),
            new SceneEdge("n_rgb", "n_out", 0),
        ]);

    [Fact]
    public void DirectBinding_MapsCcAndRespectsSoftTakeoverAcrossBankReset()
    {
        ControlRouter router = new();
        ControlTarget target = new(ControlTargetKind.NodeParam, "n_rgb", "amount");
        router.Bind(target, new ControlBinding("", MidiKind.ControlChange, 0, 74, BindMode.Direct, SoftTakeover: true));

        SceneGraph graph = SampleGraph();
        List<FrameCommand> commands = new();

        // Param amount range in fx.rgb_shift is 0..0.05; current 0.025 -> norm 0.5.
        // Sending CC 127 (norm 1.0) must NOT jump until knob crosses within tolerance of 0.5.
        router.ApplyMidiBatch([new MidiMessage(1, MidiKind.ControlChange, 1, 74, 127)],
            graph, Catalog, 0f, commands.Add);
        Assert.Empty(commands);

        // Knob reaches midpoint (64 -> ~0.504): picks up and emits SetParam.
        router.ApplyMidiBatch([new MidiMessage(2, MidiKind.ControlChange, 1, 74, 64)],
            graph, Catalog, 0f, commands.Add);
        Assert.Single(commands);
        Assert.Equal(CommandKind.SetParam, commands[0].Kind);
        Assert.Equal(1, commands[0].Slot);
        Assert.Equal(0, commands[0].ParamIndex);

        // Once picked up, moving to max works immediately; after ResetTakeover it waits for pickup again.
        router.ResetTakeover();
        commands.Clear();
        router.ApplyMidiBatch([new MidiMessage(3, MidiKind.ControlChange, 1, 74, 0)],
            graph, Catalog, 0f, commands.Add);
        Assert.Empty(commands);
    }

    [Fact]
    public void BeginLearn_BindsNextGestureAndEnforcesOneTargetPerControl()
    {
        ControlRouter router = new();
        ControlTarget bank0 = new(ControlTargetKind.SelectBank, BankIndex: 0);
        ControlTarget tap = new(ControlTargetKind.TapTempo);
        router.Bind(bank0, new ControlBinding("", MidiKind.NoteOn, 0, 36, BindMode.Trigger));

        ControlTarget? learnedTarget = null;
        ControlBinding? learnedBinding = null;
        router.LearnCompleted += (t, b) =>
        {
            learnedTarget = t;
            learnedBinding = b;
        };

        router.BeginLearn(tap);
        Assert.Equal(tap, router.PendingLearn);

        List<FrameCommand> commands = new();
        router.ApplyMidiBatch([new MidiMessage(10, MidiKind.NoteOn, 1, 36, 100)],
            SampleGraph(), Catalog, 0f, commands.Add);

        Assert.Null(router.PendingLearn);
        Assert.Equal(tap, learnedTarget);
        Assert.NotNull(learnedBinding);
        Assert.Single(router.Bindings); // replaced bank0 because physical Note 36 moved to tap
        Assert.Single(commands);
        Assert.Equal(CommandKind.TapTempo, commands[0].Kind);
    }

    [Fact]
    public void BindModes_HandleToggleMomentaryRelativeAndShellActions()
    {
        ControlRouter router = new();
        router.Bind(new ControlTarget(ControlTargetKind.NodeBypass, "n_rgb"),
            new ControlBinding("", MidiKind.NoteOn, 0, 40, BindMode.Toggle));
        router.Bind(new ControlTarget(ControlTargetKind.Crossfader),
            new ControlBinding("", MidiKind.ControlChange, 0, 10, BindMode.Relative));
        router.Bind(new ControlTarget(ControlTargetKind.ToggleRecord),
            new ControlBinding("", MidiKind.NoteOn, 0, 41, BindMode.Trigger));

        List<FrameCommand> commands = new();
        List<ControlTargetKind> shellActions = new();
        SceneGraph graph = SampleGraph();

        router.ApplyMidiBatch(
            [
                new MidiMessage(1, MidiKind.NoteOn, 1, 40, 127),
                new MidiMessage(2, MidiKind.ControlChange, 1, 10, 8), // +8/64 = +0.125
                new MidiMessage(3, MidiKind.NoteOn, 1, 41, 100),
            ],
            graph, Catalog, 0.25f, commands.Add, shellActions.Add);

        Assert.Equal(2, commands.Count);
        Assert.Equal(CommandKind.SetBypass, commands[0].Kind);
        Assert.Equal(0f, commands[0].Value);
        Assert.Equal(CommandKind.SetCrossfader, commands[1].Kind);
        Assert.Equal(0.375f, commands[1].Value, 3);
        Assert.Equal([ControlTargetKind.ToggleRecord], shellActions);
    }

    [Fact]
    public void RelativeBinding_AccumulatesAcrossBatchesWhenTheGraphRefreshesBetweenThem()
    {
        // Mirrors RenderLoop.DrainMidi iterations: each drained batch is applied (coalesced) and flushed
        // before the next batch routes, so a relative CC accumulates from the refreshed graph value.
        FakeEffect gainFx = new("fx.gain", parameters: [new EffectParam("gain", ParamType.Float, "Gain", 0.5f, 0f, 1f)]);
        using DeckPair pair = new(SceneFixtures.Compiler(gainFx), new TransportClock(new FakeTimeProvider()));
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.gain", parameters: new Dictionary<string, ParamValue>
                {
                    ["gain"] = ParamValue.Of(0.5f),
                }),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")]);
        pair.Load(Deck.A, new SceneBank("rel", "Rel", graph));
        pair.SetEditDeck(Deck.A);

        ControlRouter router = new();
        router.Bind(new ControlTarget(ControlTargetKind.NodeParam, "e", "gain"),
            new ControlBinding("", MidiKind.ControlChange, 0, 74, BindMode.Relative));
        IEffect[] catalog = [gainFx];
        List<FrameCommand> commands = new();

        // Batch 1: +8 steps of 1/64 from 0.5 -> 0.625.
        router.ApplyMidiBatch([new MidiMessage(1, MidiKind.ControlChange, 1, 74, 8)],
            pair.GraphOf(Deck.A), catalog, 0f, commands.Add);
        Assert.Single(commands);
        Assert.True(pair.ApplyCommands(CollectionsMarshal.AsSpan(commands)));
        pair.FlushEdits();
        Assert.Equal(0.625f, pair.GraphOf(Deck.A).Nodes[1].Params["gain"].X, 4);

        // Batch 2 routes against the refreshed graph: another +0.125 -> 0.75 (not stuck at 0.625).
        commands.Clear();
        router.ApplyMidiBatch([new MidiMessage(2, MidiKind.ControlChange, 1, 74, 8)],
            pair.GraphOf(Deck.A), catalog, 0f, commands.Add);
        Assert.Single(commands);
        Assert.True(pair.ApplyCommands(CollectionsMarshal.AsSpan(commands)));
        pair.FlushEdits();
        Assert.Equal(0.75f, pair.GraphOf(Deck.A).Nodes[1].Params["gain"].X, 4);
    }

    [Fact]
    public void MomentaryBinding_SameBatchOnOffEndsAtMinAfterCoalescing()
    {
        // A gate pulse inside one drained batch: the router emits Max then Min; applying the batch
        // coalesced (or sequentially with one flush, as before) ends at Min — the pulse never renders.
        FakeEffect gainFx = new("fx.gain", parameters: [new EffectParam("gain", ParamType.Float, "Gain", 0.5f, 0f, 1f)]);
        using DeckPair pair = new(SceneFixtures.Compiler(gainFx), new TransportClock(new FakeTimeProvider()));
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.gain", parameters: new Dictionary<string, ParamValue>
                {
                    ["gain"] = ParamValue.Of(0.5f),
                }),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")]);
        pair.Load(Deck.A, new SceneBank("mom", "Mom", graph));
        pair.SetEditDeck(Deck.A);

        ControlRouter router = new();
        router.Bind(new ControlTarget(ControlTargetKind.NodeParam, "e", "gain"),
            new ControlBinding("", MidiKind.NoteOn, 0, 36, BindMode.Momentary));
        IEffect[] catalog = [gainFx];
        List<FrameCommand> commands = new();

        router.ApplyMidiBatch(
            [
                new MidiMessage(1, MidiKind.NoteOn, 1, 36, 127),
                new MidiMessage(2, MidiKind.NoteOff, 1, 36, 0),
            ],
            pair.GraphOf(Deck.A), catalog, 0f, commands.Add);

        Assert.Equal(2, commands.Count);
        Assert.Equal(1f, commands[0].Value);
        Assert.Equal(0f, commands[1].Value);
        Assert.True(pair.ApplyCommands(CollectionsMarshal.AsSpan(commands)));
        pair.FlushEdits();
        Assert.Equal(0f, pair.GraphOf(Deck.A).Nodes[1].Params["gain"].X);
    }

    [Fact]
    public void ControlMapSerializer_RoundTripsEntriesAndRejectsBadSchema()
    {
        ControlMappingEntry[] entries =
        [
            new(new ControlTarget(ControlTargetKind.NodeParam, "n_rgb", "amount", 0),
                new ControlBinding("APC40", MidiKind.ControlChange, 1, 16, BindMode.Direct, MappingCurve.Exponential, 0f, 1f, true)),
            new(new ControlTarget(ControlTargetKind.SelectBank, BankIndex: 3),
                new ControlBinding("APC40", MidiKind.NoteOn, 1, 55, BindMode.Trigger)),
        ];

        string json = ControlMapSerializer.Serialize("apc40-live", entries);
        (string id, IReadOnlyList<ControlMappingEntry> loaded) = ControlMapSerializer.Deserialize(json);

        Assert.Equal("apc40-live", id);
        Assert.Equal(entries, loaded);

        Assert.Throws<ControlMapException>(() =>
            ControlMapSerializer.Deserialize(json.Replace("OpenVJ.map/1", "OpenVJ.map/9", StringComparison.Ordinal)));
    }

    private sealed class NoOpHost : IEffectHost
    {
        public string ResolveAssetPath(string relativePath) => string.Empty;
        public void Log(string message) { }
        public bool SupportsShaderLanguage(ShaderLanguage language) => language == ShaderLanguage.SkSl;
        public ICompiledShader CompileShader(string source, ShaderLanguage language, ReadOnlySpan<UniformField> layout)
            => new NoOpShader();

        public GpuTextureRef CreateTexture(int width, int height, TexturePixelFormat format) => default;
        public void ReleaseTexture(GpuTextureRef texture) { }
    }

    private sealed class NoOpShader : ICompiledShader
    {
        public void Dispose() { }
    }
}
