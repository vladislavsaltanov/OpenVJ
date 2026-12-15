using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Scene;

/// <summary>
/// Frame-path behaviour of the scheduler (plan task 1): the degrade rules first (missing source, bypass,
/// partially wired merge), then the once-per-frame parameter and lifecycle contracts. Every double is
/// headless by design: Core never sees a device.
/// </summary>
public sealed class GraphSchedulerTests
{
    private static readonly FrameContext Frame = new(1, 0.5);

    [Fact]
    public void Execute_WithoutAppliedScene_ReturnsInvalidFrame()
    {
        using GraphScheduler scheduler = new(SceneFixtures.Compiler());
        FakeRenderContext render = new();

        GpuTextureRef frame = scheduler.Execute(Frame, render, new FakeSourceProvider());

        Assert.False(frame.IsValid);
        Assert.Empty(render.Rented);
    }

    [Fact]
    public void SourceAliasesItsCaptureTexture_WithoutABlit()
    {
        using GraphScheduler scheduler = new(SceneFixtures.Compiler());
        scheduler.Apply(SceneGraph.Create(
            [SceneFixtures.Source("s", "src.camera.1"), SceneFixtures.Output("out")],
            [SceneFixtures.Edge("s", "out")]));

        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(7, 64, 64);

        GpuTextureRef frame = scheduler.Execute(Frame, render, sources);

        Assert.Equal(7, frame.SlotId);
        Assert.Empty(render.Blits);
        Assert.Empty(render.Rented);
    }

    [Fact]
    public void BypassedEffect_AliasesSourceInputToOutput_AndNeverProcesses()
    {
        FakeEffect effect = new("fx.glitch");
        using GraphScheduler scheduler = new(SceneFixtures.Compiler(effect));
        scheduler.Apply(SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.glitch", enabled: false),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")]));

        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        GpuTextureRef camera = FakeRenderContext.Texture(7, 64, 64);
        sources.Sources["src.camera.1"] = camera;

        GpuTextureRef frame = scheduler.Execute(Frame, render, sources);

        Assert.True(frame.IsValid);
        Assert.Equal(camera.SlotId, frame.SlotId); // source input aliases straight through: zero copy
        Assert.Empty(render.Blits);
        FakeEffectInstance instance = effect.Instances[0];
        Assert.Equal(0, instance.ProcessCount);
        Assert.Equal(1, instance.SetParamsCount); // the once-per-frame param contract holds on a bypass too
    }

    [Fact]
    public void BrokenEffectNode_FallsBackToPassthroughAndKeepsTheBank()
    {
        FakeEffect broken = new("fx.broken", requiresMask: true, historyFrames: 4) { ThrowOnCreate = true };
        FakeEffectHost host = new();
        EffectRegistry registry = new();
        registry.Register(broken);
        using GraphScheduler scheduler = new(new SceneCompiler(registry, host));
        scheduler.Apply(SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.broken"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")]));

        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        GpuTextureRef camera = FakeRenderContext.Texture(7, 64, 64);
        sources.Sources["src.camera.1"] = camera;
        GpuTextureRef frame = scheduler.Execute(Frame, render, sources);

        Assert.True(frame.IsValid);
        Assert.Equal(camera.SlotId, frame.SlotId); // missing-instance passthrough aliases the source input
        Assert.Empty(render.Blits);
        Assert.Contains(host.Logs, log => log.Contains("fx.broken", StringComparison.Ordinal));
        Assert.False(scheduler.Plan.RequiresPersonMask);
        Assert.Equal(0, scheduler.Plan.HistoryFramesRequired);
    }

    [Fact]
    public void BrokenEffectWithUnboundInput_ClearsInsteadOfBlittingAnInvalidTexture()
    {
        FakeEffectHost host = new();
        EffectRegistry registry = new();
        registry.Register(new FakeEffect("fx.broken") { ThrowOnCreate = true });
        using GraphScheduler scheduler = new(new SceneCompiler(registry, host));
        scheduler.Apply(SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("broken", "fx.broken"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "out")]));

        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(7, 64, 64);
        GpuTextureRef frame = scheduler.Execute(Frame, render, sources);

        Assert.True(frame.IsValid);
        Assert.Empty(render.Blits); // Blit(invalid) throws on the real backend
        Assert.Single(render.Cleared); // the broken node's rented slot is cleared instead
    }

    [Fact]
    public void BrokenEffectDoesNotStopALaterHealthyNode()
    {
        FakeEffect healthy = new("fx.healthy");
        FakeEffectHost host = new();
        EffectRegistry registry = new();
        registry.Register(new FakeEffect("fx.broken") { ThrowOnCreate = true });
        registry.Register(healthy);
        using GraphScheduler scheduler = new(new SceneCompiler(registry, host));
        scheduler.Apply(SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("broken", "fx.broken"),
                SceneFixtures.Effect("later", "fx.healthy"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "broken"), SceneFixtures.Edge("broken", "later"), SceneFixtures.Edge("later", "out")]));

        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(7, 64, 64);

        GpuTextureRef frame = scheduler.Execute(Frame, render, sources);

        Assert.True(frame.IsValid);
        Assert.Equal(1, healthy.Instances[0].ProcessCount);
    }

    [Fact]
    public void PartialMerge_OneBoundPort_PassesASingleElementSpan()
    {
        using GraphScheduler scheduler = new(SceneFixtures.Compiler());
        scheduler.Apply(SceneGraph.Create(
            [SceneFixtures.Source("s", "src.camera.1"), SceneFixtures.Merge("m"), SceneFixtures.Output("out")],
            [SceneFixtures.Edge("s", "m", 0), SceneFixtures.Edge("m", "out")]));

        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(7, 64, 64);

        scheduler.Execute(Frame, render, sources);

        MergeCall merge = Assert.Single(render.Merges);
        Assert.Equal(1, merge.InputCount);
        Assert.Equal(new[] { 7 }, merge.InputSlots);
        Assert.Empty(render.Blits); // one wired port is a one-element span, never a manual copy
    }

    [Fact]
    public void EffectChainWithoutSource_ClearsBlackAndSkipsProcessing()
    {
        FakeEffect first = new("fx.first");
        FakeEffect second = new("fx.second", historyFrames: 1);
        using GraphScheduler scheduler = new(SceneFixtures.Compiler(first, second));
        scheduler.Apply(SceneGraph.Create(
            [
                SceneFixtures.Effect("e1", "fx.first"),
                SceneFixtures.Effect("e2", "fx.second"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("e1", "e2"), SceneFixtures.Edge("e2", "out")]));

        FakeRenderContext render = new();
        GpuTextureRef frame = scheduler.Execute(Frame, render, new FakeSourceProvider());

        Assert.True(frame.IsValid);
        Assert.Equal(0, first.Instances[0].ProcessCount);
        Assert.Equal(0, second.Instances[0].ProcessCount);
        Assert.Equal(2, render.Cleared.Count); // every skipped step clears its rented slot
    }

    [Fact]
    public void GeneratorWithoutSource_StillProcesses_AndDownstreamEffectRuns()
    {
        FakeEffect generator = new("gen.x") { Category = EffectCategory.Generator };
        FakeEffect downstream = new("fx.after");
        using GraphScheduler scheduler = new(SceneFixtures.Compiler(generator, downstream));
        scheduler.Apply(SceneGraph.Create(
            [
                SceneFixtures.Effect("g", "gen.x"),
                SceneFixtures.Effect("e", "fx.after"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("g", "e"), SceneFixtures.Edge("e", "out")]));

        FakeRenderContext render = new();
        GpuTextureRef frame = scheduler.Execute(Frame, render, new FakeSourceProvider());

        Assert.True(frame.IsValid);
        Assert.Equal(1, generator.Instances[0].ProcessCount);
        Assert.Equal(1, downstream.Instances[0].ProcessCount);
    }

    [Fact]
    public void MergeWithoutBoundPorts_StillExecutes()
    {
        using GraphScheduler scheduler = new(SceneFixtures.Compiler());
        // The source is a dead branch: it only gives the frame its size, the merge has no input at all.
        scheduler.Apply(SceneGraph.Create(
            [SceneFixtures.Source("s", "src.camera.1"), SceneFixtures.Merge("m"), SceneFixtures.Output("out")],
            [SceneFixtures.Edge("m", "out")]));

        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(7, 64, 64);

        scheduler.Execute(Frame, render, sources);

        // A merge with no bound port renders black: a rented slot still holds the previous frame's pixels, so
        // "leave the target untouched" would present stale garbage as the graph output.
        Assert.Empty(render.Merges);
        Assert.Single(render.Cleared);
    }

    [Fact]
    public void BypassedMerge_PassesItsFirstPortThrough()
    {
        using GraphScheduler scheduler = new(SceneFixtures.Compiler());
        scheduler.Apply(SceneGraph.Create(
            [
                SceneFixtures.Source("bg", "src.camera.bg"),
                SceneFixtures.Source("cam", "src.camera.1"),
                SceneFixtures.Merge("m", enabled: false),
                SceneFixtures.Output("out"),
            ],
            [
                SceneFixtures.Edge("bg", "m", 0),
                SceneFixtures.Edge("cam", "m", 1),
                SceneFixtures.Edge("m", "out"),
            ]));

        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        sources.Sources["src.camera.bg"] = FakeRenderContext.Texture(4, 64, 64);
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(7, 64, 64);

        GpuTextureRef frame = scheduler.Execute(Frame, render, sources);

        Assert.Empty(render.Merges);
        Assert.Equal(4, frame.SlotId); // port 0 aliases through a bypassed merge
        Assert.Empty(render.Blits);
    }

    [Fact]
    public void Execute_WithOutputOverride_TerminalStepWritesTheTargetDirectly()
    {
        FakeEffect first = new("fx.first");
        FakeEffect last = new("fx.last");
        using GraphScheduler scheduler = new(SceneFixtures.Compiler(first, last));
        scheduler.Apply(SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e1", "fx.first"),
                SceneFixtures.Effect("e2", "fx.last"),
                SceneFixtures.Output("out"),
            ],
            [
                SceneFixtures.Edge("s", "e1"),
                SceneFixtures.Edge("e1", "e2"),
                SceneFixtures.Edge("e2", "out"),
            ]));

        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(7, 64, 64);
        GpuTextureRef target = FakeRenderContext.Texture(50, 64, 64);

        GpuTextureRef frame = scheduler.Execute(Frame, render, sources, outputOverride: target);

        Assert.Equal(target.SlotId, frame.SlotId);
        Assert.Equal(target.SlotId, last.Instances[0].LastTarget.SlotId);
        Assert.NotEqual(target.SlotId, first.Instances[0].LastTarget.SlotId);
        Assert.Empty(render.Blits);
    }

    [Fact]
    public void BypassedTerminalEffect_AliasesProducerOutput()
    {
        FakeEffect first = new("fx.first");
        FakeEffect last = new("fx.last");
        using GraphScheduler scheduler = new(SceneFixtures.Compiler(first, last));
        scheduler.Apply(SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e1", "fx.first"),
                SceneFixtures.Effect("e2", "fx.last", enabled: false),
                SceneFixtures.Output("out"),
            ],
            [
                SceneFixtures.Edge("s", "e1"),
                SceneFixtures.Edge("e1", "e2"),
                SceneFixtures.Edge("e2", "out"),
            ]));

        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(7, 64, 64);

        GpuTextureRef frame = scheduler.Execute(Frame, render, sources);

        Assert.Equal(first.Instances[0].LastTarget.SlotId, frame.SlotId);
        Assert.Empty(render.Blits);
        Assert.Equal(0, last.Instances[0].ProcessCount);
    }

    [Fact]
    public void BypassedMiddleEffect_KeepsBlitWhenDownstreamReusesTheInputSlot()
    {
        // Linear chain: the node after the bypassed one reuses the bypassed node's input slot as its
        // output. Aliasing would let it draw in-place over the texture it reads, so the copy stays.
        FakeEffect first = new("fx.first");
        FakeEffect skipped = new("fx.skipped");
        FakeEffect next = new("fx.next");
        using GraphScheduler scheduler = new(SceneFixtures.Compiler(first, skipped, next));
        scheduler.Apply(SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e1", "fx.first"),
                SceneFixtures.Effect("e2", "fx.skipped", enabled: false),
                SceneFixtures.Effect("e3", "fx.next"),
                SceneFixtures.Output("out"),
            ],
            [
                SceneFixtures.Edge("s", "e1"),
                SceneFixtures.Edge("e1", "e2"),
                SceneFixtures.Edge("e2", "e3"),
                SceneFixtures.Edge("e3", "out"),
            ]));

        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(7, 64, 64);

        GpuTextureRef frame = scheduler.Execute(Frame, render, sources);

        Assert.True(frame.IsValid);
        Assert.Equal(0, skipped.Instances[0].ProcessCount);
        Assert.Equal(1, next.Instances[0].ProcessCount);
        Assert.Equal(next.Instances[0].LastTarget.SlotId, frame.SlotId);
        Assert.Contains(render.Blits,
            blit => blit.Source == first.Instances[0].LastTarget.SlotId
                && blit.Target == next.Instances[0].LastSource.SlotId);
    }

    [Fact]
    public void MergeParams_ReachTheRenderContext()
    {
        Dictionary<string, ParamValue> parameters = new(StringComparer.Ordinal)
        {
            ["blendMode"] = 3f, // BlendMode.Multiply
            ["opacity"] = 0.5f,
            ["swapInputs"] = 1f,
        };
        using GraphScheduler scheduler = new(SceneFixtures.Compiler());
        scheduler.Apply(SceneGraph.Create(
            [
                SceneFixtures.Source("bg", "src.camera.bg"),
                SceneFixtures.Source("cam", "src.camera.1"),
                SceneFixtures.Merge("m", parameters: parameters),
                SceneFixtures.Output("out"),
            ],
            [
                SceneFixtures.Edge("bg", "m", 0),
                SceneFixtures.Edge("cam", "m", 1),
                SceneFixtures.Edge("m", "out"),
            ]));

        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        sources.Sources["src.camera.bg"] = FakeRenderContext.Texture(4, 64, 64);
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(7, 64, 64);

        scheduler.Execute(Frame, render, sources);

        MergeCall merge = Assert.Single(render.Merges);
        Assert.Equal(2, merge.InputCount);
        Assert.Equal(new[] { 4, 7 }, merge.InputSlots); // port order, not plan order
        Assert.Equal(BlendMode.Multiply, merge.Blend);
        Assert.Equal(0.5f, merge.Opacity);
        Assert.True(merge.SwapInputs);
    }

    [Fact]
    public void MissingSource_KeepsTheLastTexture_AndNeverThrows()
    {
        FakeEffect effect = new("fx.glitch");
        using GraphScheduler scheduler = new(SceneFixtures.Compiler(effect));
        scheduler.Apply(SceneGraph.Create(
            [
                SceneFixtures.Source("bg", "src.camera.bg"),
                SceneFixtures.Source("cam", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.glitch"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("bg", "e"), SceneFixtures.Edge("e", "out")]));

        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(7, 64, 64);
        sources.Sources["src.camera.bg"] = FakeRenderContext.Texture(9, 64, 64);

        scheduler.Execute(Frame, render, sources);
        Assert.Equal(9, effect.Instances[0].LastSource.SlotId);

        sources.Sources.Remove("src.camera.bg"); // camera unplugged mid-session
        scheduler.Execute(Frame, render, sources);

        Assert.Equal(2, effect.Instances[0].ProcessCount);
        Assert.Equal(9, effect.Instances[0].LastSource.SlotId);
    }

    [Fact]
    public void MissingSourceOnTheFirstFrame_RendersBlackWithoutThrowing()
    {
        FakeEffect effect = new("fx.glitch");
        using GraphScheduler scheduler = new(SceneFixtures.Compiler(effect));
        scheduler.Apply(SceneGraph.Create(
            [
                SceneFixtures.Source("bg", "src.camera.bg"),
                SceneFixtures.Source("cam", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.glitch"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("bg", "e"), SceneFixtures.Edge("e", "out")]));

        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(7, 64, 64);

        GpuTextureRef frame = scheduler.Execute(Frame, render, sources);

        // No source has produced a picture yet: skip the effect and clear its slot (zero-depth rule).
        Assert.Equal(0, effect.Instances[0].ProcessCount);
        Assert.Single(render.Cleared);
        Assert.True(frame.IsValid);
    }

    [Fact]
    public void SourceThatNeverProduced_ReturnsInvalidFrame_WithoutThrowing()
    {
        using GraphScheduler scheduler = new(SceneFixtures.Compiler());
        scheduler.Apply(SceneGraph.Create(
            [SceneFixtures.Source("cam", "src.camera.1"), SceneFixtures.Output("out")],
            [SceneFixtures.Edge("cam", "out")]));

        FakeRenderContext render = new();

        GpuTextureRef frame = scheduler.Execute(Frame, render, new FakeSourceProvider());

        Assert.False(frame.IsValid);
        Assert.Empty(render.Rented); // no known frame size yet, so nothing is rented
    }

    [Fact]
    public void Requirements_AreOrEdAcrossEnabledNodesOnly()
    {
        FakeEffect mask = new("fx.cutout", requiresMask: true, historyFrames: 4);
        FakeEffect ghost = new("fx.ghost", historyFrames: 8);
        FakeEffect parked = new("fx.trails", historyFrames: 16);
        using GraphScheduler scheduler = new(SceneFixtures.Compiler(mask, ghost, parked));
        scheduler.Apply(SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("cut", "fx.cutout"),
                SceneFixtures.Effect("g", "fx.ghost"),
                SceneFixtures.Effect("p", "fx.trails", enabled: false),
                SceneFixtures.Output("out"),
            ],
            [
                SceneFixtures.Edge("s", "cut"),
                SceneFixtures.Edge("cut", "g"),
                SceneFixtures.Edge("g", "p"),
                SceneFixtures.Edge("p", "out"),
            ]));

        Assert.True(scheduler.Plan.RequiresPersonMask);
        Assert.Equal(8, scheduler.Plan.HistoryFramesRequired);
    }

    [Fact]
    public void AutoDrivenParam_ReachesTheInstanceEveryFrame()
    {
        FakeEffect effect = new(
            "fx.animated",
            parameters: [new EffectParam("uTime", ParamType.Float, "Time", 0f, 0f, 3600f, 0.01f, AutoDriven: true)]);
        using GraphScheduler scheduler = new(SceneFixtures.Compiler(effect));
        scheduler.Apply(SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.animated"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")]));

        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(7, 64, 64);

        scheduler.Execute(new FrameContext(10, 1.25), render, sources);
        Assert.Equal(1.25f, effect.Instances[0].LastParams[0].X);

        scheduler.Execute(new FrameContext(11, 2.5), render, sources);
        Assert.Equal(2.5f, effect.Instances[0].LastParams[0].X);
        Assert.Equal(2, effect.Instances[0].SetParamsCount);
    }

    [Fact]
    public void Apply_KeepsThePreviousPlan_WhenTheNewSceneIsRejected()
    {
        FakeEffect effect = new("fx.glitch");
        using GraphScheduler scheduler = new(SceneFixtures.Compiler(effect));
        scheduler.Apply(SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.glitch"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")]));
        int steps = scheduler.Plan.Steps.Count;

        SceneGraph broken = SceneGraph.Create(
            [SceneFixtures.Source("s", "src.camera.1")], Array.Empty<SceneEdge>());

        Assert.Throws<SceneValidationException>(() => { scheduler.Apply(broken); });

        Assert.Equal(steps, scheduler.Plan.Steps.Count);
        Assert.Equal(1, effect.Instances.Count); // the old instances were not torn down
    }

    [Fact]
    public void Apply_RebuildsInstances_AndDisposesTheOldOnes()
    {
        FakeEffect effect = new("fx.glitch");
        using GraphScheduler scheduler = new(SceneFixtures.Compiler(effect));
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.glitch"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")]);

        scheduler.Apply(graph);
        FakeEffectInstance first = effect.Instances[0];
        scheduler.Apply(graph);

        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(2, effect.Instances.Count);
    }

    [Fact]
    public void ApplyPreservingInstances_ReusesSurvivingEffectsAndDisposesOnlyRemovedNodes()
    {
        FakeEffect fbm = new("gen.fbm_noise");
        FakeEffect blur = new("fx.blur");
        FakeEffect color = new("fx.color");
        using GraphScheduler scheduler = new(SceneFixtures.Compiler(fbm, blur, color));

        SceneGraph initial = SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e_fbm", "gen.fbm_noise"),
                SceneFixtures.Effect("e_blur", "fx.blur"),
                SceneFixtures.Output("out"),
            ],
            [
                SceneFixtures.Edge("s", "e_fbm"),
                SceneFixtures.Edge("e_fbm", "e_blur"),
                SceneFixtures.Edge("e_blur", "out"),
            ]);

        scheduler.Apply(initial);
        FakeEffectInstance survivingFbm = Assert.Single(fbm.Instances);
        FakeEffectInstance removedBlur = Assert.Single(blur.Instances);
        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(7, 64, 64);

        scheduler.Execute(Frame, render, sources, 64, 64);
        Assert.Equal(1, survivingFbm.InitializeCount);

        // Delete "e_blur" and add "e_color": "e_fbm" stays alive without dispose/recreate/re-init.
        SceneGraph rewired = SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e_fbm", "gen.fbm_noise"),
                SceneFixtures.Effect("e_color", "fx.color"),
                SceneFixtures.Output("out"),
            ],
            [
                SceneFixtures.Edge("s", "e_fbm"),
                SceneFixtures.Edge("e_fbm", "e_color"),
                SceneFixtures.Edge("e_color", "out"),
            ]);

        scheduler.ApplyPreservingInstances(rewired);
        scheduler.Execute(new FrameContext(2, 0.516), render, sources, 64, 64);

        Assert.Single(fbm.Instances);
        Assert.Equal(0, survivingFbm.DisposeCount);
        Assert.Equal(1, survivingFbm.InitializeCount);
        Assert.Equal(2, survivingFbm.ProcessCount);
        Assert.Equal(1, removedBlur.DisposeCount);
        FakeEffectInstance addedColor = Assert.Single(color.Instances);
        Assert.Equal(1, addedColor.InitializeCount);
        Assert.Equal(1, addedColor.ProcessCount);
    }

    [Fact]
    public void NodeHistoryRing_IsolatesOneFrameFeedbackOutputAndMultiFrameTapInput_AndReleasesTextures()
    {
        FakeEffect trails = new("fx.trails", historyFrames: 1);
        FakeEffect slitScan = new("fx.slit_scan", historyFrames: 8);
        AllocatingEffectHost host = new();
        EffectRegistry registry = new();
        registry.Register(trails);
        registry.Register(slitScan);

        using GraphScheduler scheduler = new(new SceneCompiler(registry, host));
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("t", "fx.trails"),
                SceneFixtures.Effect("ss", "fx.slit_scan"),
                SceneFixtures.Output("out"),
            ],
            [
                SceneFixtures.Edge("s", "t"),
                SceneFixtures.Edge("t", "ss"),
                SceneFixtures.Edge("ss", "out"),
            ]);
        scheduler.Apply(graph);

        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(7, 64, 64);

        // Frame 1: no prior frames in either ring -> both return invalid refs.
        scheduler.Execute(new FrameContext(1, 0.0), render, sources, 64, 64);
        Assert.Equal(9, host.Created.Count); // 1 for fx.trails + 8 for fx.slit_scan
        Assert.False(trails.Instances[0].LastHistory.IsValid);
        Assert.False(slitScan.Instances[0].LastHistory.IsValid);

        // 1-frame feedback records its own dst; 8-frame tap records its primaryInput (t's dst).
        int trailsOutputSlot = render.Rented[0].SlotId;
        int trailsRingSlot = host.Created[0].SlotId;
        Assert.Contains((trailsOutputSlot, trailsRingSlot), render.Blits);

        int slitScanFirstInput = render.Rented[0].SlotId;
        int slitScanRingSlot0 = host.Created[1].SlotId;
        Assert.Contains((slitScanFirstInput, slitScanRingSlot0), render.Blits);

        // Frame 2: both see their own isolated ring textures, never mixing each other's slots.
        scheduler.Execute(new FrameContext(2, 0.016), render, sources, 64, 64);
        Assert.Equal(trailsRingSlot, trails.Instances[0].LastHistory.SlotId);
        Assert.Equal(slitScanRingSlot0, slitScan.Instances[0].LastHistory.SlotId);

        scheduler.Dispose();
        Assert.Equal(host.Created.Select(t => t.SlotId), host.Released.Select(t => t.SlotId));
    }

    private sealed class AllocatingEffectHost : IEffectHost
    {
        private int _nextSlot = 200;

        public List<GpuTextureRef> Created { get; } = [];
        public List<GpuTextureRef> Released { get; } = [];

        public string ResolveAssetPath(string relativePath) => relativePath;
        public void Log(string message) { }
        public bool SupportsShaderLanguage(ShaderLanguage language) => true;
        public ICompiledShader CompileShader(string source, ShaderLanguage language, ReadOnlySpan<UniformField> layout)
            => new StubShader();

        public GpuTextureRef CreateTexture(int width, int height, TexturePixelFormat format)
        {
            GpuTextureRef tex = new(_nextSlot++, width, height, format);
            Created.Add(tex);
            return tex;
        }

        public void ReleaseTexture(GpuTextureRef texture) => Released.Add(texture);
    }

    [Fact]
    public void Dispose_DisposesInstancesOnce()
    {
        FakeEffect effect = new("fx.glitch");
        GraphScheduler scheduler = new(SceneFixtures.Compiler(effect));
        scheduler.Apply(SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.glitch"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")]));

        scheduler.Dispose();
        scheduler.Dispose();

        Assert.Equal(1, effect.Instances[0].DisposeCount);
    }
    [Fact]
    public void DisabledSource_StopsPresentingItsLastFrame()
    {
        using GraphScheduler scheduler = new(SceneFixtures.Compiler());
        scheduler.Apply(SceneGraph.Create(
            [
                new SceneNode("s", NodeKind.Source, "src.camera.1", false, SceneNode.EmptyParams),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "out")]));

        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(7, 64, 64);

        GpuTextureRef frame = scheduler.Execute(Frame, render, sources);

        // A disabled camera must render black, never freeze the frame it delivered before the toggle.
        Assert.False(frame.IsValid);
    }

    [Fact]
    public void BypassedEffectWithUnboundInput_ClearsInsteadOfBlittingGarbage()
    {
        FakeEffect effect = new("fx.glitch");
        using GraphScheduler scheduler = new(SceneFixtures.Compiler(effect));
        scheduler.Apply(SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.glitch", enabled: false),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("e", "out")])); // the effect has no producer on port 0

        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(7, 64, 64);

        GpuTextureRef frame = scheduler.Execute(Frame, render, sources);

        Assert.True(frame.IsValid);
        Assert.Empty(render.Blits);            // Blit(invalid) would take the frame loop down
        Assert.Equal([frame.SlotId], render.Cleared);
    }

    [Fact]
    public void MergeWithoutInputs_ClearsItsOutput()
    {
        using GraphScheduler scheduler = new(SceneFixtures.Compiler());
        scheduler.Apply(SceneGraph.Create(
            [SceneFixtures.Source("s", "src.camera.1"), SceneFixtures.Merge("m"), SceneFixtures.Output("out")],
            [SceneFixtures.Edge("m", "out")])); // no port wired

        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(7, 64, 64);

        GpuTextureRef frame = scheduler.Execute(Frame, render, sources);

        Assert.True(frame.IsValid);
        Assert.Empty(render.Merges);
        Assert.Equal([frame.SlotId], render.Cleared); // a rented slot still holds the previous frame's pixels
    }

    [Fact]
    public void RuntimeEffectFailure_DegradesBrokenNodeToPassthrough_WithoutDisablingRestOfGraph()
    {
        FakeEffect bad = new("fx.bad", parameters: [new EffectParam("gain", ParamType.Float, "Gain", 0.5f, 0f, 1f, 0.01f)])
        {
            ThrowOnProcess = true,
        };
        FakeEffect good = new("fx.good");
        FakeEffectHost host = new();
        EffectRegistry registry = new();
        registry.Register(bad);
        registry.Register(good);
        using GraphScheduler scheduler = new(new SceneCompiler(registry, host));
        SceneNode badNode = SceneFixtures.Effect("e_bad", "fx.bad");
        SceneNode goodNode = SceneFixtures.Effect("e_good", "fx.good");
        SceneGraph graph = SceneGraph.Create(
            [SceneFixtures.Source("s", "src.camera.1"), badNode, goodNode, SceneFixtures.Output("out")],
            [SceneFixtures.Edge("s", "e_bad"), SceneFixtures.Edge("e_bad", "e_good"), SceneFixtures.Edge("e_good", "out")]);
        scheduler.Apply(graph);

        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        GpuTextureRef camera = FakeRenderContext.Texture(7, 64, 64);
        sources.Sources["src.camera.1"] = camera;

        // Frame 1: bad node throws in Process -> bypassed to passthrough, downstream good node still processes.
        GpuTextureRef frame1 = scheduler.Execute(Frame, render, sources);
        Assert.True(frame1.IsValid);
        Assert.Equal(1, bad.Instances[0].ProcessCount);
        Assert.Equal(1, good.Instances[0].ProcessCount);
        Assert.Equal(camera.SlotId, good.Instances[0].LastSource.SlotId); // faulted node aliases its source input
        Assert.DoesNotContain(render.Blits, blit => blit.Source == camera.SlotId);
        Assert.Single(host.Logs);

        // Frame 2: faulted node stays bypassed without re-throwing or spamming logs, while good keeps running.
        GpuTextureRef frame2 = scheduler.Execute(new FrameContext(2, 1.0), render, sources);
        Assert.True(frame2.IsValid);
        Assert.Equal(1, bad.Instances[0].ProcessCount);
        Assert.Equal(2, good.Instances[0].ProcessCount);
        Assert.Single(host.Logs);

        // Editing the faulted node clears its fault flag so recovery is possible after parameter/state fix.
        bad.Instances[0].ThrowOnProcess = false;
        SceneGraph edited = SceneGraph.Create(
            [
                graph.Nodes[0],
                badNode with { Params = new Dictionary<string, ParamValue> { ["gain"] = ParamValue.Of(0.8f) } },
                goodNode,
                graph.Nodes[3],
            ],
            graph.Edges);
        Assert.True(scheduler.ApplyNodeEdits(edited));

        GpuTextureRef frame3 = scheduler.Execute(new FrameContext(3, 1.5), render, sources);
        Assert.True(frame3.IsValid);
        Assert.Equal(2, bad.Instances[0].ProcessCount);
        Assert.Equal(3, good.Instances[0].ProcessCount);
    }

    [Fact]
    public void RuntimeInitializeAndSetParamsAndMergeFailures_AreIsolatedPerNode()
    {
        FakeEffect initBad = new("fx.init_bad") { ThrowOnInitialize = true };
        FakeEffect paramsBad = new("fx.params_bad") { ThrowOnSetParams = true };
        FakeEffect good = new("fx.good");
        FakeEffectHost host = new();
        EffectRegistry registry = new();
        registry.Register(initBad);
        registry.Register(paramsBad);
        registry.Register(good);
        using GraphScheduler scheduler = new(new SceneCompiler(registry, host));
        scheduler.Apply(SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e1", "fx.init_bad"),
                SceneFixtures.Effect("e2", "fx.params_bad"),
                SceneFixtures.Merge("m"),
                SceneFixtures.Effect("e3", "fx.good"),
                SceneFixtures.Output("out"),
            ],
            [
                SceneFixtures.Edge("s", "e1"),
                SceneFixtures.Edge("e1", "e2"),
                SceneFixtures.Edge("e2", "m", 0),
                SceneFixtures.Edge("m", "e3"),
                SceneFixtures.Edge("e3", "out"),
            ]));

        FakeRenderContext render = new() { ThrowOnMerge = true };
        FakeSourceProvider sources = new();
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(7, 64, 64);

        GpuTextureRef frame = scheduler.Execute(Frame, render, sources);
        Assert.True(frame.IsValid);
        Assert.Equal(0, initBad.Instances[0].ProcessCount);
        Assert.Equal(0, paramsBad.Instances[0].ProcessCount);
        Assert.Equal(1, good.Instances[0].ProcessCount);
        Assert.Equal(3, host.Logs.Count);
    }

    [Fact]
    public void ExecuteEffect_DeliversAllInputPortsAndUnwiredSlotsAsInvalid()
    {
        EffectInputPort[] ports =
        [
            new("a", "A", PortFallbackKind.Transparent),
            new("b", "B", PortFallbackKind.Black),
            new("mask", "Mask", PortFallbackKind.Black),
        ];
        FakeEffect multi = new("fx.masked_blend") { InputPortsOverride = ports };
        SceneCompiler compiler = SceneFixtures.Compiler(multi);
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("s1", "src.camera.1"),
                SceneFixtures.Source("s2", "src.camera.2"),
                SceneFixtures.Effect("mb", "fx.masked_blend"),
                SceneFixtures.Output("out"),
            ],
            [
                SceneFixtures.Edge("s1", "mb", toPort: 0),
                SceneFixtures.Edge("s2", "mb", toPort: 2),
                SceneFixtures.Edge("mb", "out"),
            ]);

        using GraphScheduler scheduler = new(compiler);
        scheduler.Apply(graph);
        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(11, 1280, 720);
        sources.Sources["src.camera.2"] = FakeRenderContext.Texture(22, 1280, 720);

        scheduler.Execute(Frame, render, sources);

        GpuTextureRef[] received = multi.Instances[0].LastInputs;
        Assert.Equal(3, received.Length);
        Assert.Equal(11, received[0].SlotId);
        Assert.False(received[1].IsValid);
        Assert.Equal(22, received[2].SlotId);
    }

    [Fact]
    public void ApplyNodeEdits_ForwardsGradientChangesInPlaceWithoutRecompile()
    {
        FakeEffect fx = new("fx.gradient_map");
        SceneCompiler compiler = SceneFixtures.Compiler(fx);
        GradientValue initialGrad = GradientPresets.Thermal;
        GradientValue updatedGrad = GradientPresets.Rainbow;

        SceneGraph initial = SceneGraph.Create(
            [
                SceneFixtures.Source("s1", "src.camera.1"),
                SceneFixtures.Effect("gm", "fx.gradient_map") with
                {
                    Gradients = new Dictionary<string, GradientValue> { ["gradient"] = initialGrad },
                },
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s1", "gm"), SceneFixtures.Edge("gm", "out")]);

        using GraphScheduler scheduler = new(compiler);
        scheduler.Apply(initial);
        Assert.Single(fx.Instances);
        Assert.Equal(initialGrad, fx.Instances[0].LastGradients?["gradient"]);

        SceneGraph edited = SceneGraph.Create(
            [
                initial.Nodes[0],
                initial.Nodes[1] with
                {
                    Gradients = new Dictionary<string, GradientValue> { ["gradient"] = updatedGrad },
                },
                initial.Nodes[2],
            ],
            initial.Edges);

        Assert.True(scheduler.ApplyNodeEdits(edited));
        Assert.Single(fx.Instances);
        Assert.Equal(updatedGrad, fx.Instances[0].LastGradients?["gradient"]);
    }
}

// Shared headless doubles for the Scene suite live in this file so the plan's file list stays exact.
internal static class SceneFixtures
{
    public static SceneCompiler Compiler(params IEffect[] effects)
    {
        EffectRegistry registry = new();
        foreach (IEffect effect in effects)
            registry.Register(effect);
        return new SceneCompiler(registry, new FakeEffectHost());
    }

    public static SceneNode Source(string instanceId, string sourceId)
        => new(instanceId, NodeKind.Source, sourceId, true, SceneNode.EmptyParams);

    public static SceneNode Effect(string instanceId, string effectId, bool enabled = true,
        Dictionary<string, ParamValue>? parameters = null)
        => new(instanceId, NodeKind.Effect, effectId, enabled, parameters ?? SceneNode.EmptyParams);

    public static SceneNode Merge(string instanceId, bool enabled = true,
        Dictionary<string, ParamValue>? parameters = null)
        => new(instanceId, NodeKind.Merge, "core.merge", enabled, parameters ?? SceneNode.EmptyParams);

    public static SceneNode Output(string instanceId)
        => new(instanceId, NodeKind.Output, "core.output", true, SceneNode.EmptyParams);

    public static SceneEdge Edge(string from, string to, int toPort = 0) => new(from, to, toPort);
}

internal sealed class FakeEffect : IEffect
{
    private readonly EffectParam[] _parameters;
    private readonly bool _requiresMask;
    private readonly int _historyFrames;

    public FakeEffect(string id, bool requiresMask = false, int historyFrames = 0,
        params EffectParam[] parameters)
    {
        Id = id;
        _requiresMask = requiresMask;
        _historyFrames = historyFrames;
        _parameters = parameters;
    }

    public string Id { get; }

    public string Title => Id;

    public EffectCategory Category { get; init; } = EffectCategory.Glitch;

    public IReadOnlyList<EffectInputPort> InputPorts => InputPortsOverride ?? [new("in", "Вход")];

    public IReadOnlyList<EffectInputPort>? InputPortsOverride { get; init; }

    public IReadOnlyList<EffectParam> Params => _parameters;

    public List<FakeEffectInstance> Instances { get; } = [];

    public bool ThrowOnCreate { get; init; }

    public bool ThrowOnInitialize { get; init; }

    public bool ThrowOnSetParams { get; init; }

    public bool ThrowOnProcess { get; init; }

    public IEffectInstance Create(IEffectHost host)
    {
        if (ThrowOnCreate)
            throw new InvalidOperationException($"shader for {Id} failed to compile");
        FakeEffectInstance instance = new(_requiresMask, _historyFrames)
        {
            ThrowOnInitialize = ThrowOnInitialize,
            ThrowOnSetParams = ThrowOnSetParams,
            ThrowOnProcess = ThrowOnProcess,
        };
        Instances.Add(instance);
        return instance;
    }
}

internal sealed class FakeEffectInstance : IEffectInstance
{
    private readonly bool _requiresMask;
    private readonly int _historyFrames;

    public FakeEffectInstance(bool requiresMask, int historyFrames)
    {
        _requiresMask = requiresMask;
        _historyFrames = historyFrames;
    }

    public int ProcessCount { get; private set; }

    public int SetParamsCount { get; private set; }

    public int InitializeCount { get; private set; }

    public int DisposeCount { get; private set; }

    public FrameInfo LastFrame { get; private set; }

    public GpuTextureRef LastSource { get; private set; }

    public GpuTextureRef[] LastInputs { get; private set; } = [];

    public IReadOnlyDictionary<string, GradientValue>? LastGradients { get; private set; }

    public GpuTextureRef LastTarget { get; private set; }

    /// <summary>Ring frame 1 as this instance saw it during <see cref="Process"/>; proves deck-scoped history.</summary>
    public GpuTextureRef LastHistory { get; private set; }

    public ParamValue[] LastParams { get; private set; } = [];

    public bool ThrowOnInitialize { get; set; }

    public bool ThrowOnSetParams { get; set; }

    public bool ThrowOnProcess { get; set; }

    public int HistoryFramesRequired => _historyFrames;

    public bool RequiresPersonMask => _requiresMask;

    public void SetParams(ReadOnlySpan<ParamValue> values)
    {
        SetParamsCount++;
        LastParams = values.ToArray();
        if (ThrowOnSetParams)
            throw new InvalidOperationException("SetParams failure");
    }

    public void Initialize(in FrameInfo frame)
    {
        InitializeCount++;
        LastFrame = frame;
        if (ThrowOnInitialize)
            throw new InvalidOperationException("Initialize failure");
    }

    public void SetGradients(IReadOnlyDictionary<string, GradientValue>? gradients)
        => LastGradients = gradients;

    public void ProcessMulti(in FrameContext ctx, IRenderContext render, ReadOnlySpan<GpuTextureRef> inputs, GpuTextureRef dst)
    {
        LastInputs = inputs.ToArray();
        Process(in ctx, render, inputs.Length > 0 ? inputs[0] : default, dst);
    }

    public void Process(in FrameContext ctx, IRenderContext render, GpuTextureRef src, GpuTextureRef dst)
    {
        ProcessCount++;
        LastSource = src;
        LastTarget = dst;
        LastHistory = render.GetHistoryFrame(1);
        if (ThrowOnProcess)
            throw new InvalidOperationException("Process failure");
    }

    public void Dispose() => DisposeCount++;
}

internal sealed class FakeEffectHost : IEffectHost
{
    public List<string> Logs { get; } = [];

    public string ResolveAssetPath(string relativePath) => relativePath;

    public void Log(string message) => Logs.Add(message);

    public bool SupportsShaderLanguage(ShaderLanguage language) => true;

    public ICompiledShader CompileShader(string source, ShaderLanguage language, ReadOnlySpan<UniformField> layout)
        => new StubShader();

    public GpuTextureRef CreateTexture(int width, int height, TexturePixelFormat format) => default;
    public void ReleaseTexture(GpuTextureRef texture) { }
}

internal sealed class StubShader : ICompiledShader
{
}

internal sealed class FakeSourceProvider : ISourceFrameProvider
{
    public Dictionary<string, GpuTextureRef> Sources { get; } = new(StringComparer.Ordinal);

    public bool TryGetSource(string sourceId, out GpuTextureRef texture)
        => Sources.TryGetValue(sourceId, out texture);
}

internal readonly record struct MergeCall(int InputCount, int[] InputSlots, BlendMode Blend, float Opacity,
    bool SwapInputs);

internal sealed class FakeRenderContext : IRenderContext
{
    private int _nextSlot = 1;

    public GpuTextureRef MaskTexture { get; set; } = Texture(900, 256, 256);

    public List<GpuTextureRef> Rented { get; } = [];

    public List<(int Source, int Target)> Blits { get; } = [];

    public List<MergeCall> Merges { get; } = [];
    public List<int> Cleared { get; } = [];

    public int PassCount { get; private set; }

    public bool ThrowOnMerge { get; set; }

    public GpuTextureRef GetHistoryFrame(int framesAgo) => default;

    public GpuTextureRef GetMaskTexture() => MaskTexture;

    public GpuTextureRef RentTempTexture(int width, int height,
        TexturePixelFormat format = TexturePixelFormat.Rgba8)
    {
        GpuTextureRef texture = Texture(_nextSlot++, width, height);
        Rented.Add(texture);
        return texture;
    }

    public void DrawShader(ICompiledShader shader, GpuTextureRef target, ReadOnlySpan<byte> uniformBlock)
        => PassCount++;

    public void DrawPass(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination,
        ReadOnlySpan<byte> uniformBlock) => PassCount++;

    public void DrawPass2(ICompiledShader shader, GpuTextureRef source, GpuTextureRef history,
        GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock) => PassCount++;

    public void DrawPassHistory(ICompiledShader shader, GpuTextureRef source,
        ReadOnlySpan<GpuTextureRef> history, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
        => PassCount++;

    public void Clear(GpuTextureRef target) => Cleared.Add(target.SlotId);

    public void Blit(GpuTextureRef source, GpuTextureRef target, BlendMode blend = BlendMode.Normal)
        => Blits.Add((source.SlotId, target.SlotId));

    public void Merge(GpuTextureRef target, ReadOnlySpan<GpuTextureRef> inputs, BlendMode blend, float opacity,
        bool swapInputs)
    {
        if (ThrowOnMerge)
            throw new InvalidOperationException("Merge failure");
        int[] slots = new int[inputs.Length];
        for (int i = 0; i < inputs.Length; i++)
            slots[i] = inputs[i].SlotId;
        Merges.Add(new MergeCall(inputs.Length, slots, blend, opacity, swapInputs));
    }

    public static GpuTextureRef Texture(int slotId, int width, int height)
        => new(slotId, width, height, TexturePixelFormat.Rgba8);
}
