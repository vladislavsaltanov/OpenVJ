using Microsoft.Extensions.Time.Testing;
using OpenVJ.Control.Banks;
using OpenVJ.Control.Commands;
using OpenVJ.Control.Modulation;
using OpenVJ.Control.Transport;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;
using OpenVJ.Tests.Scene;
using Xunit;

using OpenVJ.Core.Modulation;

namespace OpenVJ.Tests.Control;

/// <summary>
/// Deck pair (spec §12.3): the crossfader decides who runs, a sleeping deck costs nothing, an edit lands on the edit
/// deck only, and a bank the engine rejects never replaces the one on air.
/// </summary>
public sealed class DeckPairTests
{
    private static readonly FrameContext Frame = new(1, 0.5);

    [Fact]
    public void CrossfaderAtZero_RunsOnlyDeckA()
    {
        FakeEffect effectA = new("fx.a");
        FakeEffect effectB = new("fx.b");
        using DeckPair pair = NewPair(effectA, effectB);
        pair.Load(Deck.A, Bank("a", effectA));
        pair.Load(Deck.B, Bank("b", effectB));
        pair.SetCrossfader(0f);

        FakeRenderContext render = new();
        Assert.True(pair.Render(in Frame, render, Camera(), Target()));

        Assert.Equal(1, effectA.Instances[^1].ProcessCount);
        Assert.Equal(0, effectB.Instances[^1].ProcessCount); // a sleeping deck is never executed
        Assert.Empty(render.Rented);                          // terminal slot aliases the target: no rent, no blit
        Assert.Empty(render.Merges);
        Assert.Empty(render.Blits);
        Assert.Equal(Target().SlotId, effectA.Instances[^1].LastTarget.SlotId);
        Assert.True(pair.IsSleeping(Deck.B));
        Assert.False(pair.IsSleeping(Deck.A));
        Assert.Equal(1f, pair.LevelFor(Deck.A));
        Assert.Equal(0f, pair.LevelFor(Deck.B));

        pair.SetCrossfader(1f); // the other extreme: B takes over and A stops costing anything
        int processedByA = effectA.Instances[^1].ProcessCount;
        FakeRenderContext awakeB = new();
        Assert.True(pair.Render(in Frame, awakeB, Camera(), Target()));

        Assert.Equal(1, effectB.Instances[^1].ProcessCount);
        Assert.Equal(processedByA, effectA.Instances[^1].ProcessCount);
        Assert.Empty(awakeB.Rented);
        Assert.Empty(awakeB.Blits);
    }

    [Fact]
    public void CrossfaderAtHalf_RunsBothAndMergesAtTheFaderLevel()
    {
        FakeEffect effectA = new("fx.a");
        FakeEffect effectB = new("fx.b");
        using DeckPair pair = NewPair(effectA, effectB);
        pair.Load(Deck.A, Bank("a", effectA));
        pair.Load(Deck.B, Bank("b", effectB));
        pair.SetCrossfader(0.5f);

        FakeRenderContext render = new();
        Assert.True(pair.Render(in Frame, render, Camera(), Target()));

        Assert.Equal(1, effectA.Instances[^1].ProcessCount);
        Assert.Equal(1, effectB.Instances[^1].ProcessCount);
        Assert.Equal(2, render.Rented.Count);
        Assert.Empty(render.Blits);

        MergeCall merge = Assert.Single(render.Merges);
        Assert.Equal(2, merge.InputCount);
        Assert.Equal(BlendMode.Normal, merge.Blend);
        Assert.Equal(0.5f, merge.Opacity);
        Assert.False(merge.SwapInputs);
    }

    [Fact]
    public void CrossfaderExtremes_SleepTheInaudibleDeck()
    {
        using DeckPair pair = NewPair(new FakeEffect("fx.a"));

        pair.SetCrossfader(0f);
        Assert.True(pair.IsSleeping(Deck.B));
        Assert.False(pair.IsSleeping(Deck.A));

        pair.SetCrossfader(1f);
        Assert.True(pair.IsSleeping(Deck.A));
        Assert.False(pair.IsSleeping(Deck.B));

        pair.SetCrossfader(0.5f);
        Assert.False(pair.IsSleeping(Deck.A));
        Assert.False(pair.IsSleeping(Deck.B));
        Assert.Equal(0.5f, pair.LevelFor(Deck.A));
        Assert.Equal(0.5f, pair.LevelFor(Deck.B));

        pair.SetCrossfader(2f); // clamped, never thrown
        Assert.Equal(1f, pair.Crossfader);
    }

    [Fact]
    public void SetParam_EditsOnlyTheEditDeck()
    {
        FakeEffect levelA = new("fx.a", parameters: [Gain()]);
        FakeEffect levelB = new("fx.b", parameters: [Gain()]);
        using DeckPair pair = NewPair(levelA, levelB);
        pair.Load(Deck.A, Bank("a", levelA));
        pair.Load(Deck.B, Bank("b", levelB));
        pair.SetEditDeck(Deck.A);

        Assert.True(pair.ApplyCommand(new FrameCommand(CommandKind.SetParam, 1, 0, 0.25f, float.NaN)));
        pair.FlushEdits();

        Assert.Equal(0.25f, pair.GraphOf(Deck.A).Nodes[1].Params["gain"].X);
        Assert.False(pair.GraphOf(Deck.B).Nodes[1].Params.ContainsKey("gain"));

        // The staged edit reached the scheduler, not just the model.
        Assert.True(pair.Render(in Frame, new FakeRenderContext(), Camera(), Target()));
        Assert.Equal(0.25f, levelA.Instances[^1].LastParams[0].X);
        Assert.Empty(levelB.Instances[^1].LastParams);
    }

    [Fact]
    public void ApplyCommands_CoalescesToLastValuePerParameterAndLastBypass()
    {
        FakeEffect level = new("fx.a", parameters:
        [
            Gain(),
            new EffectParam("level", ParamType.Float, "Level", 0f, 0f, 1f),
        ]);
        using DeckPair pair = NewPair(level);
        pair.Load(Deck.A, Bank("a", level));
        pair.SetEditDeck(Deck.A);

        FrameCommand[] batch =
        [
            new(CommandKind.SetParam, 1, 0, 0.1f, float.NaN),
            new(CommandKind.SetParam, 1, 1, 0.3f, float.NaN),
            new(CommandKind.SetParam, 1, 0, 0.9f, float.NaN), // supersedes the first gain edit
            new(CommandKind.SetBypass, 1, 0, 0f, float.NaN),
            new(CommandKind.SetBypass, 1, 0, 1f, float.NaN), // last bypass wins: enabled
        ];
        Assert.True(pair.ApplyCommands(batch));
        pair.FlushEdits();

        SceneNode edited = pair.GraphOf(Deck.A).Nodes[1];
        Assert.Equal(0.9f, edited.Params["gain"].X);
        Assert.Equal(0.3f, edited.Params["level"].X);
        Assert.True(edited.Enabled);

        Assert.True(pair.Render(in Frame, new FakeRenderContext(), Camera(), Target()));
        Assert.Equal(0.9f, level.Instances[^1].LastParams[0].X);
        Assert.Equal(0.3f, level.Instances[^1].LastParams[1].X);
    }

    [Fact]
    public void ApplyCommands_DeckSwitchBreaksTheSegment_SoEditsLandOnTheirOwnDeck()
    {
        FakeEffect levelA = new("fx.a", parameters: [Gain()]);
        FakeEffect levelB = new("fx.b", parameters: [Gain()]);
        using DeckPair pair = NewPair(levelA, levelB);
        pair.Load(Deck.A, Bank("a", levelA));
        pair.Load(Deck.B, Bank("b", levelB));
        pair.SetEditDeck(Deck.A);

        FrameCommand[] batch =
        [
            new(CommandKind.SetParam, 1, 0, 0.25f, float.NaN),
            new(CommandKind.SelectDeck, 1, 0, 0f, float.NaN),
            new(CommandKind.SetParam, 1, 0, 0.75f, float.NaN),
        ];
        Assert.True(pair.ApplyCommands(batch));
        pair.FlushEdits();

        Assert.Equal(0.25f, pair.GraphOf(Deck.A).Nodes[1].Params["gain"].X);
        Assert.Equal(0.75f, pair.GraphOf(Deck.B).Nodes[1].Params["gain"].X);
    }

    [Fact]
    public void SelectDeck_MovesTheEditTarget()
    {
        FakeEffect levelA = new("fx.a", parameters: [Gain()]);
        FakeEffect levelB = new("fx.b", parameters: [Gain()]);
        using DeckPair pair = NewPair(levelA, levelB);
        pair.Load(Deck.A, Bank("a", levelA));
        pair.Load(Deck.B, Bank("b", levelB));
        pair.SetEditDeck(Deck.A);

        Assert.True(pair.ApplyCommand(new FrameCommand(CommandKind.SelectDeck, 1, 0, 0f, float.NaN)));
        Assert.Equal(Deck.B, pair.EditDeck);

        Assert.True(pair.ApplyCommand(new FrameCommand(CommandKind.SetParam, 1, 0, 0.25f, float.NaN)));
        pair.FlushEdits();

        Assert.Equal(0.25f, pair.GraphOf(Deck.B).Nodes[1].Params["gain"].X);
        Assert.False(pair.GraphOf(Deck.A).Nodes[1].Params.ContainsKey("gain"));
    }

    [Fact]
    public void SelectBank_LoadsThatBankIntoTheEditDeck()
    {
        FakeEffect effectA = new("fx.a");
        FakeEffect effectB = new("fx.b");
        using DeckPair pair = NewPair(effectA, effectB);
        pair.Load(Deck.A, Bank("a", effectA));
        pair.Load(Deck.B, Bank("b", effectB)); // the second bank a pair is shown gets index 1
        pair.SetEditDeck(Deck.A);

        Assert.True(pair.ApplyCommand(new FrameCommand(CommandKind.SelectBank, 1, 0, 0f, float.NaN)));

        Assert.Equal("b", pair.BankOf(Deck.A)!.Id);
        Assert.Equal("b", pair.BankOf(Deck.B)!.Id);
        Assert.Equal("b", pair.BankOf(pair.EditDeck)!.Id);
    }

    [Fact]
    public void InvalidBank_KeepsThePreviousOne()
    {
        FakeEffect effectA = new("fx.a");
        using DeckPair pair = NewPair(effectA);
        pair.Load(Deck.A, Bank("a", effectA));

        // No output node: the compiler rejects it, and the deck on air must keep rendering.
        SceneGraph headless = SceneGraph.Create(
            [SceneFixtures.Source("s", CameraSource)], Array.Empty<SceneEdge>());
        pair.Load(Deck.A, new SceneBank("broken", "Broken", headless));

        Assert.Equal("a", pair.BankOf(Deck.A)!.Id);
        Assert.Equal(3, pair.GraphOf(Deck.A).Nodes.Count);
        Assert.True(pair.Render(in Frame, new FakeRenderContext(), Camera(), Target()));
    }

    [Fact]
    public void TapTempo_ReachesTheTransportClock()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time, bpm: 90.0);
        using DeckPair pair = new(SceneFixtures.Compiler(), clock);

        Assert.True(pair.ApplyCommand(new FrameCommand(CommandKind.TapTempo, 0, 0, 0f, float.NaN)));
        Assert.Equal(TransportSource.Tap, clock.Source);
        Assert.Equal(90.0, clock.Bpm, 9);

        time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.True(pair.ApplyCommand(new FrameCommand(CommandKind.TapTempo, 0, 0, 0f, float.NaN)));
        Assert.Equal(120.0, clock.Bpm, 1);
    }

    [Fact]
    public void Render_WithoutAUsableOutput_ReturnsFalse()
    {
        FakeRenderContext render = new();

        using (DeckPair empty = NewPair())
            Assert.False(empty.Render(in Frame, render, new FakeSourceProvider(), Target()));

        // A loaded bank whose source never produced has nothing to present either.
        FakeEffect effectA = new("fx.a");
        SceneGraph bare = SceneGraph.Create(
            [SceneFixtures.Source("s", CameraSource), SceneFixtures.Output("out")],
            [SceneFixtures.Edge("s", "out")]);
        using DeckPair starved = NewPair(effectA);
        starved.Load(Deck.A, new SceneBank("bare", "Bare", bare));

        Assert.False(starved.Render(in Frame, render, new FakeSourceProvider(), Target()));
    }

    [Fact]
    public void BankRoutes_BindTheirSourceAndModulateTheDeclaredParameter()
    {
        FakeEffect effect = new("fx.a", parameters: [Gain()]);
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        using DeckPair pair = new(SceneFixtures.Compiler(effect), clock);
        ModSource lfo = new("lfo", ModSourceKind.Lfo, "LFO", RateHz: 1.0, TempoSynced: true);
        ModRoute route = new("lfo", "e/gain", Depth: 1f);

        pair.Load(Deck.A, Bank("a", effect) with { Sources = [lfo], Routes = [route] });

        Assert.Same(lfo, Assert.Single(pair.BankOf(Deck.A)!.Sources!));
        Assert.Same(route, Assert.Single(pair.BankOf(Deck.A)!.Routes!));

        // A quarter beat: the sine is at its top, so the default 0 sits at the middle of the 0..1 range.
        time.Advance(TimeSpan.FromMilliseconds(125));
        Assert.True(pair.Render(new FrameContext(2, 0.125), new FakeRenderContext(), Camera(), Target()));
        Assert.Equal(0.5f, effect.Instances[^1].LastParams[0].X, 3);
    }

    [Fact]
    public void SetParamAndBypass_PreserveControlEdges()
    {
        FakeEffect effect = new("fx.a", parameters: [Gain()]);
        using DeckPair pair = NewPair(effect);
        SceneNode sine = new("c_sin", NodeKind.ControlSource, ControlNodeCatalog.SineId, true, SceneNode.EmptyParams);
        ControlEdge cable = new("c_sin", "value", "e", "gain", Amount: 1f, Bipolar: false);
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("s", CameraSource),
                SceneFixtures.Effect("e", effect.Id),
                SceneFixtures.Output("out"),
                sine,
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")],
            [cable]);
        pair.Load(Deck.A, new SceneBank("mod", "Modulated", graph));
        pair.SetEditDeck(Deck.A);

        Assert.True(pair.ApplyCommand(new FrameCommand(CommandKind.SetParam, 1, 0, 0.25f, float.NaN)));
        Assert.True(pair.ApplyCommand(new FrameCommand(CommandKind.SetBypass, 1, 0, 0f, float.NaN)));
        pair.FlushEdits();

        Assert.Equal(cable, Assert.Single(pair.GraphOf(Deck.A).ControlEdges));
    }

    [Fact]
    public void HotFeedbackSwap_CommitsStartWithTheFeedbackBankAndStopWhenBypassed()
    {
        FakeEffect plain = new("fx.plain");
        FakeEffect trail = new("fx.trail", historyFrames: 1);
        using DeckPair pair = NewPair(plain, trail);
        pair.Load(Deck.A, Bank("a", plain));
        pair.SetCrossfader(0f);

        DeckHistoryRecordingContext noHistory = new();
        Assert.True(pair.Render(in Frame, noHistory, Camera(), Target()));
        Assert.Empty(noHistory.CommittedDecks);

        // Hot-swap to a feedback bank on the running deck: the plan now requires one history frame,
        // so commits start (the backend reallocates its ring to the new depth on the next commit).
        pair.Load(Deck.A, Bank("b", trail));
        DeckHistoryRecordingContext withHistory = new();
        Assert.True(pair.Render(in Frame, withHistory, Camera(), Target()));
        Assert.Equal([Deck.A], withHistory.CommittedDecks);
        Assert.Equal([1], withHistory.CommittedRequired);

        // Bypassing the feedback node removes it from the plan requirement: commits stop again.
        Assert.True(pair.ApplyCommand(new FrameCommand(CommandKind.SetBypass, 1, 0, 0f, float.NaN)));
        pair.FlushEdits();
        DeckHistoryRecordingContext bypassed = new();
        Assert.True(pair.Render(in Frame, bypassed, Camera(), Target()));
        Assert.Empty(bypassed.CommittedDecks);
        Assert.Contains(Deck.A, bypassed.Released);

        // Un-bypassing resumes commits without a bank reload.
        Assert.True(pair.ApplyCommand(new FrameCommand(CommandKind.SetBypass, 1, 0, 1f, float.NaN)));
        pair.FlushEdits();
        DeckHistoryRecordingContext resumed = new();
        Assert.True(pair.Render(in Frame, resumed, Camera(), Target()));
        Assert.Equal([Deck.A], resumed.CommittedDecks);
    }

    [Fact]
    public void Render_ScopesHistoryPerDeckAndCommitsEachDecksOwnOutput()
    {
        FakeEffect effectA = new("fx.a", historyFrames: 2);
        FakeEffect effectB = new("fx.b", historyFrames: 1);
        using DeckPair pair = NewPair(effectA, effectB);
        pair.Load(Deck.A, Bank("a", effectA));
        pair.Load(Deck.B, Bank("b", effectB));
        pair.SetCrossfader(0.5f);
        DeckHistoryRecordingContext render = new();

        Assert.True(pair.Render(in Frame, render, Camera(), Target()));

        // Each deck executes against its own ring and commits its own output, not the crossfade mix.
        Assert.Equal([Deck.A, Deck.B], render.Begun);
        Assert.Equal([Deck.A, Deck.B], render.CommittedDecks);
        Assert.NotEqual(render.Committed[0].Frame.SlotId, render.Committed[1].Frame.SlotId);
        Assert.Equal(41, effectA.Instances[^1].LastHistory.SlotId);
        Assert.Equal(42, effectB.Instances[^1].LastHistory.SlotId);
        Assert.Equal([2, 1], render.CommittedRequired); // each commit carries its deck's plan depth
        Assert.Empty(render.Released);
    }

    [Fact]
    public void Render_WithoutHistoryEffect_DoesNotCommitAndReleasesStaleRing()
    {
        FakeEffect effect = new("fx.a"); // historyFrames: 0 — the plan reads no history
        using DeckPair pair = NewPair(effect);
        pair.Load(Deck.A, Bank("a", effect));
        pair.SetCrossfader(0f);
        DeckHistoryRecordingContext render = new();

        Assert.True(pair.Render(in Frame, render, Camera(), Target()));

        Assert.Empty(render.CommittedDecks); // no full-frame history copy for a history-free scene
        Assert.Equal([Deck.A, Deck.B], render.Released); // A: no history reads; B: sleeping. Stale rings are freed.
    }

    [Fact]
    public void Render_ReleasesTheSleepingDecksHistory()
    {
        FakeEffect effectA = new("fx.a", historyFrames: 1);
        FakeEffect effectB = new("fx.b", historyFrames: 1);
        using DeckPair pair = NewPair(effectA, effectB);
        pair.Load(Deck.A, Bank("a", effectA));
        pair.Load(Deck.B, Bank("b", effectB));
        pair.SetCrossfader(0f);
        DeckHistoryRecordingContext render = new();

        Assert.True(pair.Render(in Frame, render, Camera(), Target()));

        Assert.Equal([Deck.B], render.Released);
        Assert.Equal([Deck.A], render.Begun);
        Assert.Equal([Deck.A], render.CommittedDecks);
        Assert.Equal(0, effectB.Instances[^1].ProcessCount);
    }

    [Fact]
    public void Render_IsolatesBrokenEffectInDeckA_SoBothDecksKeepRendering()
    {
        FakeEffect badA = new("fx.badA") { ThrowOnProcess = true };
        FakeEffect goodB = new("fx.goodB");
        using DeckPair pair = NewPair(badA, goodB);
        pair.Load(Deck.A, Bank("a", badA));
        pair.Load(Deck.B, Bank("b", goodB));
        pair.SetCrossfader(0.5f);

        FakeRenderContext render = new();
        Assert.True(pair.Render(in Frame, render, Camera(), Target()));

        Assert.Equal(1, badA.Instances[^1].ProcessCount);
        Assert.Equal(1, goodB.Instances[^1].ProcessCount);
        Assert.Single(render.Merges);
        Assert.Equal(2, render.Merges[0].InputCount);
    }

    [Fact]
    public void SetParam_OnTheOutputNode_UpdatesTheBankSettingsWithoutRebuildingEffects()
    {
        FakeEffect effect = new("fx.a");
        using DeckPair pair = NewPair(effect);
        pair.Load(Deck.A, Bank("a", effect));
        pair.SetEditDeck(Deck.A);
        int instancesBefore = effect.Instances.Count;

        // Bank graph order is source, effect, output: node 2 owns the output settings, slots 0 and 1.
        Assert.True(pair.ApplyCommand(new FrameCommand(CommandKind.SetParam, 2, 0, 2f, float.NaN))); // 1080p
        Assert.True(pair.ApplyCommand(new FrameCommand(CommandKind.SetParam, 2, 1, 2f, float.NaN))); // 60 fps
        pair.FlushEdits();

        SceneNode output = pair.GraphOf(Deck.A).Nodes[2];
        Assert.Equal(2f, output.Params[OutputNodeCatalog.ResolutionParamId].X);
        Assert.Equal(2f, output.Params[OutputNodeCatalog.FpsParamId].X);
        Assert.Equal(instancesBefore, effect.Instances.Count);
    }

    [Fact]
    public void TryUpdatePositions_PreservesLiveParamsAndInstancesWithoutRebuild()
    {
        FakeEffect effect = new("fx.a", parameters: [Gain()]);
        using DeckPair pair = NewPair(effect);
        SceneBank bank = Bank("a", effect);
        pair.Load(Deck.A, bank);
        pair.SetEditDeck(Deck.A);
        int instancesBefore = effect.Instances.Count;

        Assert.True(pair.ApplyCommand(new FrameCommand(CommandKind.SetParam, 1, 0, 0.77f, float.NaN)));
        Assert.True(pair.ApplyCommand(new FrameCommand(CommandKind.SetBypass, 1, 0, 0f, float.NaN)));
        pair.FlushEdits();

        // Incoming drag graph carries stale params/bypass but identical topology and updated canvas position.
        SceneNode[] moved = bank.Graph.Nodes.ToArray();
        moved[1] = moved[1] with { Position = new CanvasPosition(240f, 180f) };
        SceneGraph dragged = SceneGraph.Create(moved, bank.Graph.Edges);

        Assert.True(pair.TryUpdatePositions(Deck.A, dragged));
        Assert.Equal(instancesBefore, effect.Instances.Count);
        SceneNode live = pair.GraphOf(Deck.A).Nodes[1];
        Assert.Equal(0.77f, live.Params["gain"].X, 4);
        Assert.False(live.Enabled);
        Assert.Equal(new CanvasPosition(240f, 180f), live.Position);
    }

    [Fact]
    public void TryUpdateControlEdges_PreservesLiveParamsAndUpdatesSchedulerImmediately()
    {
        FakeEffect effect = new("fx.a", parameters: [Gain()]);
        using DeckPair pair = NewPair(effect);
        SceneNode lfo = new("c_sin", NodeKind.ControlSource, ControlNodeCatalog.SineId, true, SceneNode.EmptyParams);
        SceneNode gainNode = SceneFixtures.Effect("e", effect.Id);
        SceneGraph initial = SceneGraph.Create(
            [SceneFixtures.Source("s", CameraSource), gainNode, SceneFixtures.Output("out"), lfo],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")]);

        pair.Load(Deck.A, new SceneBank("edge", "Edge", initial));
        pair.SetEditDeck(Deck.A);

        // Edit parameter and bypass via command queue (slot 1 is "e").
        Assert.True(pair.ApplyCommand(new FrameCommand(CommandKind.SetParam, 1, 0, 0.83f, float.NaN)));
        Assert.True(pair.ApplyCommand(new FrameCommand(CommandKind.SetBypass, 1, 0, 0f, float.NaN)));
        pair.FlushEdits();

        // UI sends a structural control-edge edit built from stale node params/bypass and a moved position.
        ControlEdge cable = new("c_sin", "value", "e", "gain", Amount: 0.5f, Bipolar: false);
        SceneNode[] staleNodes = initial.Nodes.ToArray();
        staleNodes[1] = staleNodes[1] with { Position = new CanvasPosition(120f, 90f) };
        SceneGraph staleControlUpdate = SceneGraph.Create(staleNodes, initial.Edges, [cable]);

        Assert.True(pair.TryUpdateControlEdges(Deck.A, staleControlUpdate));

        SceneNode live = pair.GraphOf(Deck.A).Nodes[1];
        Assert.Equal(0.83f, live.Params["gain"].X, 4);
        Assert.False(live.Enabled);
        Assert.Equal(new CanvasPosition(120f, 90f), live.Position);
        Assert.Equal(cable, Assert.Single(pair.GraphOf(Deck.A).ControlEdges));

        // Enable "e" and verify scheduler immediately runs with preserved param + new control modulation.
        Assert.True(pair.ApplyCommand(new FrameCommand(CommandKind.SetBypass, 1, 0, 1f, float.NaN)));
        pair.FlushEdits();
        Assert.True(pair.Render(new FrameContext(1, 0.25), new FakeRenderContext(), Camera(), Target()));
        Assert.InRange(effect.Instances[^1].LastParams[0].X, 0.83f, 1.0f);
    }

    [Fact]
    public void TryUpdatePositions_PropagatesGradientEditsToLiveEffectWithoutRebuild()
    {
        FakeEffect effect = new("fx.grad", parameters:
        [
            Gain(),
            new EffectParam("gradient", ParamType.Gradient, "Gradient", GradientPresets.Thermal),
        ]);
        using DeckPair pair = NewPair(effect);
        SceneBank bank = Bank("g", effect);
        pair.Load(Deck.A, bank);
        pair.SetEditDeck(Deck.A);
        int instancesBefore = effect.Instances.Count;

        // Live scalar edit must stay intact when UI pushes a Gradient-only graph update.
        Assert.True(pair.ApplyCommand(new FrameCommand(CommandKind.SetParam, 1, 0, 0.65f, float.NaN)));
        pair.FlushEdits();

        GradientValue twoStop = GradientValue.Create(
            [new(0f, 0.05f, 0.03f, 0.16f), new(1f, 1f, 0.98f, 0.72f)],
            stepInterpolation: true);
        SceneNode[] editedNodes = bank.Graph.Nodes.ToArray();
        editedNodes[1] = editedNodes[1] with
        {
            Gradients = new Dictionary<string, GradientValue> { ["gradient"] = twoStop },
        };
        SceneGraph gradientUpdated = SceneGraph.Create(editedNodes, bank.Graph.Edges);

        Assert.True(pair.TryUpdatePositions(Deck.A, gradientUpdated));
        Assert.Equal(instancesBefore, effect.Instances.Count);

        SceneNode live = pair.GraphOf(Deck.A).Nodes[1];
        Assert.Equal(0.65f, live.Params["gain"].X, 4);
        Assert.NotNull(live.Gradients);
        Assert.Equal(twoStop, live.Gradients["gradient"]);

        FakeEffectInstance liveInstance = Assert.Single(effect.Instances);
        Assert.NotNull(liveInstance.LastGradients);
        Assert.Equal(twoStop, liveInstance.LastGradients["gradient"]);
    }

    [Fact]
    public void TryUpdateControlEdges_PreservesGradientEditsSynchronizedWithScheduler()
    {
        FakeEffect effect = new("fx.grad", parameters:
        [
            Gain(),
            new EffectParam("gradient", ParamType.Gradient, "Gradient", GradientPresets.Thermal),
        ]);
        using DeckPair pair = NewPair(effect);
        SceneNode lfo = new("c_sin", NodeKind.ControlSource, ControlNodeCatalog.SineId, true, SceneNode.EmptyParams);
        SceneNode gradNode = SceneFixtures.Effect("e", effect.Id);
        SceneGraph initial = SceneGraph.Create(
            [SceneFixtures.Source("s", CameraSource), gradNode, SceneFixtures.Output("out"), lfo],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")]);

        pair.Load(Deck.A, new SceneBank("edge-grad", "EdgeGrad", initial));
        pair.SetEditDeck(Deck.A);

        GradientValue neon = GradientPresets.CyberNeon;
        ControlEdge cable = new("c_sin", "value", "e", "gain", Amount: 0.5f, Bipolar: false);
        SceneNode[] updatedNodes = initial.Nodes.ToArray();
        updatedNodes[1] = updatedNodes[1] with
        {
            Gradients = new Dictionary<string, GradientValue> { ["gradient"] = neon },
        };
        SceneGraph controlUpdate = SceneGraph.Create(updatedNodes, initial.Edges, [cable]);

        Assert.True(pair.TryUpdateControlEdges(Deck.A, controlUpdate));

        SceneNode live = pair.GraphOf(Deck.A).Nodes[1];
        Assert.NotNull(live.Gradients);
        Assert.Equal(neon, live.Gradients["gradient"]);
        FakeEffectInstance liveEdgeInstance = effect.Instances[^1];
        Assert.NotNull(liveEdgeInstance.LastGradients);
        Assert.Equal(neon, liveEdgeInstance.LastGradients["gradient"]);
    }

    [Fact]
    public void ApplyTopologyEdit_PreservesSurvivingEffectsWhenAnotherNodeIsDeleted()
    {
        FakeEffect fbm = new("gen.fbm_noise");
        FakeEffect extra = new("fx.extra");
        using DeckPair pair = NewPair(fbm, extra);

        SceneGraph initial = SceneGraph.Create(
            [
                SceneFixtures.Source("s", CameraSource),
                SceneFixtures.Effect("e_fbm", fbm.Id),
                SceneFixtures.Effect("e_extra", extra.Id),
                SceneFixtures.Output("out"),
            ],
            [
                SceneFixtures.Edge("s", "e_fbm"),
                SceneFixtures.Edge("e_fbm", "e_extra"),
                SceneFixtures.Edge("e_extra", "out"),
            ]);
        pair.Load(Deck.A, new SceneBank("live", "Live", initial));
        pair.SetEditDeck(Deck.A);

        SceneGraph afterDelete = SceneGraph.Create(
            [
                SceneFixtures.Source("s", CameraSource),
                SceneFixtures.Effect("e_fbm", fbm.Id),
                SceneFixtures.Output("out"),
            ],
            [
                SceneFixtures.Edge("s", "e_fbm"),
                SceneFixtures.Edge("e_fbm", "out"),
            ]);

        pair.ApplyTopologyEdit(Deck.A, new SceneBank("live", "Live", afterDelete));

        FakeEffectInstance surviving = Assert.Single(fbm.Instances);
        Assert.Equal(0, surviving.DisposeCount);
        FakeEffectInstance removed = Assert.Single(extra.Instances);
        Assert.Equal(1, removed.DisposeCount);
    }

    private const string CameraSource = "src.camera.1";

    private static DeckPair NewPair(params FakeEffect[] effects)
        => new(SceneFixtures.Compiler(effects), new TransportClock(new FakeTimeProvider()));

    private static SceneBank Bank(string id, FakeEffect effect)
    {
        SceneGraph graph = SceneGraph.Create(
            [
                SceneFixtures.Source("s", CameraSource),
                SceneFixtures.Effect("e", effect.Id),
                SceneFixtures.Output("out"),
            ],
            [SceneFixtures.Edge("s", "e"), SceneFixtures.Edge("e", "out")]);
        return new SceneBank(id, $"Bank {id}", graph);
    }

    private static EffectParam Gain() => new("gain", ParamType.Float, "Gain", 0f, 0f, 1f);

    private static FakeSourceProvider Camera()
    {
        FakeSourceProvider sources = new();
        sources.Sources[CameraSource] = FakeRenderContext.Texture(7, 64, 64);
        return sources;
    }

    private static GpuTextureRef Target() => FakeRenderContext.Texture(50, 64, 64);

    /// <summary>
    /// Render context that also provides deck-scoped history: each deck's <c>GetHistoryFrame(1)</c> resolves to a
    /// distinct slot, so a wrong scope shows up as A seeing B's frame, and every deck-scoped call is recorded.
    /// </summary>
    private sealed class DeckHistoryRecordingContext : IRenderContext, IDeckHistoryPort
    {
        private Deck _activeDeck;
        private int _nextSlot = 1000;

        public List<Deck> Begun { get; } = [];

        public List<Deck> Released { get; } = [];

        public List<(Deck Deck, GpuTextureRef Frame)> Committed { get; } = [];

        public List<Deck> CommittedDecks { get; } = [];

        public void BeginDeckHistory(Deck deck)
        {
            _activeDeck = deck;
            Begun.Add(deck);
        }

        public List<int> CommittedRequired { get; } = [];

        public void CommitDeckHistory(Deck deck, GpuTextureRef frame, int requiredFrames)
        {
            Committed.Add((deck, frame));
            CommittedDecks.Add(deck);
            CommittedRequired.Add(requiredFrames);
        }

        public void ReleaseDeckHistory(Deck deck) => Released.Add(deck);

        public GpuTextureRef GetHistoryFrame(int framesAgo)
            => framesAgo == 1 ? FakeRenderContext.Texture(_activeDeck == Deck.A ? 41 : 42, 64, 64) : default;

        public GpuTextureRef GetMaskTexture() => FakeRenderContext.Texture(900, 256, 256);

        public GpuTextureRef RentTempTexture(int width, int height,
            TexturePixelFormat format = TexturePixelFormat.Rgba8)
            => FakeRenderContext.Texture(_nextSlot++, width, height);

        public void DrawShader(ICompiledShader shader, GpuTextureRef target, ReadOnlySpan<byte> uniformBlock)
        {
        }

        public void DrawPass(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination,
            ReadOnlySpan<byte> uniformBlock)
        {
        }

        public void DrawPass2(ICompiledShader shader, GpuTextureRef source, GpuTextureRef history,
            GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
        {
        }

        public void DrawPassHistory(ICompiledShader shader, GpuTextureRef source,
            ReadOnlySpan<GpuTextureRef> history, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
        {
        }

        public void Blit(GpuTextureRef source, GpuTextureRef target, BlendMode blend = BlendMode.Normal)
        {
        }

        public void Clear(GpuTextureRef target)
        {
        }

        public void Merge(GpuTextureRef target, ReadOnlySpan<GpuTextureRef> inputs, BlendMode blend, float opacity,
            bool swapInputs)
        {
        }
    }
}
