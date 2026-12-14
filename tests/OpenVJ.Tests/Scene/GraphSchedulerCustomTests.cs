using System.Collections.Generic;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Scene;

/// <summary>
/// Scheduler plumbing for custom function nodes: <c>SetCustom</c> is pushed on create/reuse when the node's
/// <see cref="SceneNode.Custom"/> changes, and missing argument slots fall back to declared defaults.
/// </summary>
public sealed class GraphSchedulerCustomTests
{
    private static readonly FrameContext Frame = new(1, 0.5);

    private static EffectParam[] ArgParams()
    {
        EffectParam[] parameters = new EffectParam[8];
        for (int i = 0; i < 8; i++)
            parameters[i] = new EffectParam($"arg{i}", ParamType.Float, $"Arg {i + 1}", 0f, -4f, 4f, 0.01f);
        return parameters;
    }

    private static SceneGraph CustomGraph(CustomNodeData custom, Dictionary<string, ParamValue>? parameters = null)
    {
        SceneNode node = new("n_custom", NodeKind.Effect, CustomNodeRules.VideoEffectId, true,
            parameters ?? SceneNode.EmptyParams, Custom: custom);
        return SceneGraph.Create(
            [SceneFixtures.Source("s", "src.camera.1"), node, SceneFixtures.Output("out")],
            [SceneFixtures.Edge("s", "n_custom"), SceneFixtures.Edge("n_custom", "out")]);
    }

    private static (GraphScheduler Scheduler, FakeSourceProvider Sources, RecordingCustomEffect Effect) Setup()
    {
        FakeEffectHost host = new();
        EffectRegistry registry = new();
        RecordingCustomEffect effect = new();
        registry.Register(effect);
        GraphScheduler scheduler = new(new SceneCompiler(registry, host));
        FakeSourceProvider sources = new();
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(7, 64, 64);
        return (scheduler, sources, effect);
    }

    [Fact]
    public void SetCustom_PushedOnceOnInstantiate_WithoutRepeatingAcrossFrames()
    {
        (GraphScheduler scheduler, FakeSourceProvider sources, RecordingCustomEffect effect) = Setup();
        using GraphScheduler disposable = scheduler;
        CustomNodeData custom = new("out.rgb *= amount;", "input", [new CustomArg("amount", 0.5f)]);
        scheduler.Apply(CustomGraph(custom));

        FakeRenderContext render = new();
        scheduler.Execute(Frame, render, sources);
        scheduler.Execute(new FrameContext(2, 0.6), render, sources);

        RecordingCustomInstance instance = Assert.Single(effect.Instances);
        CustomCall call = Assert.Single(instance.CustomCalls);
        Assert.Equal(custom.Code, call.Code);
        Assert.Equal(custom.InputName, call.InputName);
        Assert.Equal(["amount"], call.ArgNames);
    }

    [Fact]
    public void SetCustom_PushedAgainWhenCustomDataChangesInPlace()
    {
        (GraphScheduler scheduler, FakeSourceProvider sources, RecordingCustomEffect effect) = Setup();
        using GraphScheduler disposable = scheduler;
        CustomNodeData first = new("out.rgb *= 1.0;", "input", []);
        scheduler.Apply(CustomGraph(first));

        FakeRenderContext render = new();
        scheduler.Execute(Frame, render, sources);

        CustomNodeData second = new("out.rgb *= 2.0;", "src", [new CustomArg("gain", 2f)]);
        SceneGraph updated = CustomGraph(second);
        Assert.True(scheduler.ApplyNodeEdits(updated));
        scheduler.Execute(new FrameContext(2, 0.6), render, sources);

        // Same instance reused: ApplyNodeEdits must not teardown the GPU instance for a body change.
        RecordingCustomInstance instance = Assert.Single(effect.Instances);
        Assert.Equal(2, instance.CustomCalls.Count);
        Assert.Equal(second.Code, instance.CustomCalls[1].Code);
        Assert.Equal(second.InputName, instance.CustomCalls[1].InputName);
        Assert.Equal(["gain"], instance.CustomCalls[1].ArgNames);
    }

    [Fact]
    public void MissingArgSlots_UseDeclaredDefaults_AndExplicitParamsOverrideThem()
    {
        (GraphScheduler scheduler, FakeSourceProvider sources, RecordingCustomEffect effect) = Setup();
        using GraphScheduler disposable = scheduler;
        CustomNodeData custom = new("out.rgb *= amount;", "input", [new CustomArg("amount", 1.5f)]);

        scheduler.Apply(CustomGraph(custom));
        FakeRenderContext render = new();
        scheduler.Execute(Frame, render, sources);

        RecordingCustomInstance instance = Assert.Single(effect.Instances);
        Assert.Equal(1.5f, instance.LastParams[0]);

        SceneGraph overridden = CustomGraph(custom,
            new Dictionary<string, ParamValue> { ["arg0"] = ParamValue.Of(-2f) });
        Assert.True(scheduler.ApplyNodeEdits(overridden));
        scheduler.Execute(new FrameContext(2, 0.6), render, sources);

        Assert.Equal(-2f, instance.LastParams[0]);
    }

    private sealed record CustomCall(string? Code, string? InputName, IReadOnlyList<string>? ArgNames);

    private sealed class RecordingCustomEffect : IEffect
    {
        public List<RecordingCustomInstance> Instances { get; } = [];

        public string Id => CustomNodeRules.VideoEffectId;

        public string Title => "Custom";

        public EffectCategory Category => EffectCategory.Math;

        public IReadOnlyList<EffectParam> Params { get; } = ArgParams();

        public IEffectInstance Create(IEffectHost host)
        {
            RecordingCustomInstance instance = new();
            Instances.Add(instance);
            return instance;
        }
    }

    private sealed class RecordingCustomInstance : IEffectInstance
    {
        public List<CustomCall> CustomCalls { get; } = [];

        public float[] LastParams { get; private set; } = [];

        public int HistoryFramesRequired => 0;

        public bool RequiresPersonMask => false;

        public void SetCustom(string? code, string? inputName, IReadOnlyList<string>? argNames)
            => CustomCalls.Add(new CustomCall(code, inputName, argNames));

        public void SetParams(ReadOnlySpan<ParamValue> values)
        {
            LastParams = new float[values.Length];
            for (int i = 0; i < values.Length; i++)
                LastParams[i] = values[i].X;
        }

        public void Initialize(in FrameInfo frame)
        {
        }

        public void Process(in FrameContext ctx, IRenderContext render, GpuTextureRef src, GpuTextureRef dst)
        {
        }

        public void Dispose()
        {
        }
    }
}
