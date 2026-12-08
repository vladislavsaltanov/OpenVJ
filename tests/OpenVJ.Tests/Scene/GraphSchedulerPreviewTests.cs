using OpenVJ.Control.Banks;
using OpenVJ.Control.Transport;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Scene;

/// <summary>
/// Hover-preview capture surface: the scheduler fires <see cref="GraphScheduler.StepOutputHook"/> right after
/// each video step writes its output slot — before a later step reuses (and overwrites) that slot within the
/// same frame. Reading outputs after the frame instead would show the hovered node whatever later writer
/// landed in its slot, which is exactly the wrong-thumbnail bug this pins. A sleeping deck never executes,
/// so its hook never fires.
/// </summary>
public sealed class GraphSchedulerPreviewTests
{
    private static readonly FrameContext Frame = new(1, 0.5);

    [Fact]
    public void Hook_FiresForEveryVideoStep_InExecutionOrder_SkippingOutput()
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

        List<string> hooked = [];
        scheduler.StepOutputHook = (instanceId, _) => hooked.Add(instanceId);

        FakeSourceProvider sources = new();
        GpuTextureRef camera = FakeRenderContext.Texture(7, 64, 64);
        sources.Sources["src.camera.1"] = camera;

        scheduler.Execute(Frame, new FakeRenderContext(), sources);

        Assert.Equal(["s", "e"], hooked); // the Output step renders nothing and must not fire
    }

    [Fact]
    public void Hook_FiresBeforeLaterStepReusesTheSlot()
    {
        // Screenshot regression: Камера → Dither → Slit Scan → Выход with Gradient Map disconnected. The
        // disconnected step runs last and reuses Dither's slot, so a post-frame read of Dither's output shows
        // Gradient Map's black frame. The hook must observe Dither while its own pixels are still in the slot.
        FakeEffect effect = new("fx.glitch");
        using GraphScheduler scheduler = new(SceneFixtures.Compiler(effect));
        scheduler.Apply(SceneGraph.Create(
            [
                SceneFixtures.Source("s", "src.camera.1"),
                SceneFixtures.Effect("dither", "fx.glitch"),
                SceneFixtures.Effect("slit", "fx.glitch"),
                SceneFixtures.Effect("grad", "fx.glitch"),
                SceneFixtures.Output("out"),
            ],
            [
                SceneFixtures.Edge("s", "dither"),
                SceneFixtures.Edge("dither", "slit"),
                SceneFixtures.Edge("slit", "out"),
            ]));

        List<(string Id, int SlotId)> hooked = [];
        scheduler.StepOutputHook = (instanceId, texture) => hooked.Add((instanceId, texture.SlotId));

        FakeSourceProvider sources = new();
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(7, 64, 64);

        scheduler.Execute(Frame, new FakeRenderContext(), sources);

        Assert.Equal(["s", "dither", "slit", "grad"], hooked.Select(h => h.Id));
        // Dither and the disconnected node share one physical slot texture (ping-pong reuse): the hook saw
        // Dither's capture strictly before-grad wrote that same texture.
        Assert.Equal(hooked[1].SlotId, hooked[3].SlotId);
    }

    [Fact]
    public void SourceThatNeverProduced_DoesNotFireTheHook()
    {
        using GraphScheduler scheduler = new(SceneFixtures.Compiler());
        scheduler.Apply(SceneGraph.Create(
            [SceneFixtures.Source("s", "src.camera.1"), SceneFixtures.Output("out")],
            [SceneFixtures.Edge("s", "out")]));

        List<string> hooked = [];
        scheduler.StepOutputHook = (instanceId, _) => hooked.Add(instanceId);

        scheduler.Execute(Frame, new FakeRenderContext(), new FakeSourceProvider());

        Assert.Empty(hooked);
    }

    [Fact]
    public void SleepingDeck_NeverFiresTheHook()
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
        decks.SetCrossfader(1f); // deck A sleeps; only B executes

        List<Deck> hookedDecks = [];
        decks.SetPreviewHook((deck, _, _) => hookedDecks.Add(deck));

        FakeSourceProvider sources = new();
        sources.Sources["src.camera.1"] = FakeRenderContext.Texture(7, 64, 64);
        Assert.True(decks.Render(in Frame, new FakeRenderContext(), sources, FakeRenderContext.Texture(50, 64, 64)));

        Assert.NotEmpty(hookedDecks);
        Assert.All(hookedDecks, deck => Assert.Equal(Deck.B, deck));
    }
}
