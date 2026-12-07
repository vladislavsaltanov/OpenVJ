using OpenVJ.Control.Banks;
using OpenVJ.Control.Transport;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Scene;

/// <summary>
/// Track 4 preview surface: the scheduler exposes what every video step produced in the last frame, and a deck that
/// sleeps reports nothing. The pump reads these inside the frame, so an unwired source or a parked deck must read
/// as "no thumbnail", never as a stale or foreign texture.
/// </summary>
public sealed class GraphSchedulerPreviewTests
{
    private static readonly FrameContext Frame = new(1, 0.5);

    [Fact]
    public void EmptyPlan_ReportsZeroSteps()
    {
        using GraphScheduler scheduler = new(SceneFixtures.Compiler());

        Assert.Equal(0, scheduler.OutputStepCount);
        Assert.False(scheduler.TryGetStepOutput(0, out string instanceId, out GpuTextureRef texture));
        Assert.Equal(string.Empty, instanceId);
        Assert.False(texture.IsValid);
    }

    [Fact]
    public void EveryVideoStep_ExposesItsOwnOutputTexture()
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

        FakeRenderContext render = new();
        FakeSourceProvider sources = new();
        GpuTextureRef camera = FakeRenderContext.Texture(7, 64, 64);
        sources.Sources["src.camera.1"] = camera;

        GpuTextureRef terminal = scheduler.Execute(Frame, render, sources);

        Assert.Equal(3, scheduler.OutputStepCount);

        Assert.True(scheduler.TryGetStepOutput(0, out string sourceId, out GpuTextureRef sourceTexture));
        Assert.Equal("s", sourceId);
        Assert.Equal(camera.SlotId, sourceTexture.SlotId);

        Assert.True(scheduler.TryGetStepOutput(1, out string effectId, out GpuTextureRef effectTexture));
        Assert.Equal("e", effectId);
        Assert.Equal(terminal.SlotId, effectTexture.SlotId);
        Assert.NotEqual(camera.SlotId, effectTexture.SlotId);

        // The Output step renders nothing: the pump must skip it instead of reading the terminal slot twice.
        Assert.False(scheduler.TryGetStepOutput(2, out string outputId, out GpuTextureRef outputTexture));
        Assert.Equal(string.Empty, outputId);
        Assert.False(outputTexture.IsValid);
    }

    [Fact]
    public void SourceThatNeverProduced_ReportsNoTexture()
    {
        using GraphScheduler scheduler = new(SceneFixtures.Compiler());
        scheduler.Apply(SceneGraph.Create(
            [SceneFixtures.Source("s", "src.camera.1"), SceneFixtures.Output("out")],
            [SceneFixtures.Edge("s", "out")]));

        scheduler.Execute(Frame, new FakeRenderContext(), new FakeSourceProvider());

        Assert.False(scheduler.TryGetStepOutput(0, out _, out GpuTextureRef texture));
        Assert.False(texture.IsValid);
    }

    [Fact]
    public void StepIndexOutOfRange_IsRejected()
    {
        using GraphScheduler scheduler = new(SceneFixtures.Compiler());
        scheduler.Apply(SceneGraph.Create(
            [SceneFixtures.Source("s", "src.camera.1"), SceneFixtures.Output("out")],
            [SceneFixtures.Edge("s", "out")]));

        Assert.False(scheduler.TryGetStepOutput(-1, out _, out _));
        Assert.False(scheduler.TryGetStepOutput(99, out _, out _));
    }

    [Fact]
    public void DisposedScheduler_ReportsNothing()
    {
        GraphScheduler scheduler = new(SceneFixtures.Compiler());
        scheduler.Apply(SceneGraph.Create(
            [SceneFixtures.Source("s", "src.camera.1"), SceneFixtures.Output("out")],
            [SceneFixtures.Edge("s", "out")]));
        scheduler.Dispose();

        Assert.Equal(0, scheduler.OutputStepCount);
        Assert.False(scheduler.TryGetStepOutput(0, out _, out _));
    }

    [Fact]
    public void SleepingDeck_ReportsZeroNodeSteps()
    {
        FakeEffect effect = new("fx.glitch");
        using DeckPair decks = new(SceneFixtures.Compiler(effect), new TransportClock(TimeProvider.System));
        SceneBank bank = new("bank", "Bank", SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("e", "fx.glitch"),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")]));
        decks.Load(Deck.A, bank);
        decks.Load(Deck.B, bank);

        // Fader fully on B: deck A is parked and must cost the preview pump nothing.
        decks.SetCrossfader(1f);

        Assert.Equal(0, decks.NodeStepCount(Deck.A));
        Assert.False(decks.TryGetNodeOutput(Deck.A, 0, out _, out GpuTextureRef texture));
        Assert.False(texture.IsValid);
        Assert.Equal(3, decks.NodeStepCount(Deck.B));
    }
}
