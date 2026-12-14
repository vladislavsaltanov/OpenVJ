using OpenVJ.Control.Commands;
using OpenVJ.Control.Modulation;
using OpenVJ.Core.Modulation;
using OpenVJ.Control.Transport;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Control.Banks;

/// <summary>
/// The A/B output stage (spec §12.3): two independent decks over one compiler, each with its own scheduler and
/// modulation matrix, blended through the crossfader. The sleeping deck is never executed — zero passes, zero
/// rentals, no mask, no history — so a bank switch is a load off air plus a fader move.
/// <para>
/// Every mutator runs on the render thread at the frame boundary; getters publish safe snapshots for the UI
/// thread. Parameter and bypass commands stage a cloned node and are compiled once per frame in
/// <see cref="FlushEdits"/>, so a slider drag costs one rebuild per frame instead of one per tick.
/// </para>
/// </summary>
public sealed class DeckPair : IDisposable
{
    private readonly SceneCompiler _compiler;
    private readonly ITransportClock _clock;
    private readonly DeckSlot _a;
    private readonly DeckSlot _b;

    /// <summary>Banks this pair has been shown, in first-successful-load order: <see cref="CommandKind.SelectBank"/> addresses this list.</summary>
    private readonly List<SceneBank> _banks = new();

    private int _editDeck;
    private float _crossfader;
    private bool _disposed;

    public DeckPair(SceneCompiler compiler, ITransportClock clock)
    {
        _compiler = compiler ?? throw new ArgumentNullException(nameof(compiler));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));

        _a = new DeckSlot(compiler, clock, "A");
        _b = new DeckSlot(compiler, clock, "B");
    }

    public Deck EditDeck => Volatile.Read(ref _editDeck) == 0 ? Deck.A : Deck.B;

    /// <summary>[Query] The deck the A/B fader lets through right now.</summary>
    public float Crossfader => Volatile.Read(ref _crossfader);

    /// <summary>[Query] True when <paramref name="deck"/> is parked at the opposite crossfader extreme and costs zero GPU work.</summary>
    public bool IsDeckSleeping(Deck deck) => IsSleeping(deck);

    /// <summary>[Query] Active graphs for both awake decks; sleeping deck returns null.</summary>
    public (SceneGraph? DeckA, SceneGraph? DeckB) AwakeGraphs =>
        (IsSleeping(Deck.A) ? null : Volatile.Read(ref _a.Graph),
         IsSleeping(Deck.B) ? null : Volatile.Read(ref _b.Graph));

    /// <summary>[Query] True when either awake deck wants the person mask; a sleeping deck costs nothing.</summary>
    public bool RequiresPersonMask =>
        (!IsSleeping(Deck.A) && _a.Scheduler.Plan.RequiresPersonMask)
        || (!IsSleeping(Deck.B) && _b.Scheduler.Plan.RequiresPersonMask);

    /// <summary>[Query] Deepest history ring the awake decks read; 0 means no node samples history this frame.</summary>
    public int HistoryFramesRequired => Math.Max(
        IsSleeping(Deck.A) ? 0 : _a.Scheduler.Plan.HistoryFramesRequired,
        IsSleeping(Deck.B) ? 0 : _b.Scheduler.Plan.HistoryFramesRequired);

    /// <summary>[Command] Chooses the deck that parameter and bypass commands edit.</summary>
    public void SetEditDeck(Deck deck) => Volatile.Write(ref _editDeck, deck == Deck.B ? 1 : 0);

    /// <summary>
    /// [Command] Compiles the bank and binds its sources and routes atomically. A bank the engine rejects keeps the
    /// previous one running and is logged: a bad preset must not black a deck out.
    /// </summary>
    public void Load(Deck deck, SceneBank bank) => LoadCore(deck, bank, preserveMatchingInstances: false);

    /// <summary>
    /// [Command] Applies a live structural edit (add/delete/rewire node) while preserving existing effect instances
    /// for surviving nodes so procedural phase/time accumulators keep running without resetting.
    /// </summary>
    public void ApplyTopologyEdit(Deck deck, SceneBank bank) => LoadCore(deck, bank, preserveMatchingInstances: true);

    private void LoadCore(Deck deck, SceneBank bank, bool preserveMatchingInstances)
    {
        ArgumentNullException.ThrowIfNull(bank);
        ObjectDisposedException.ThrowIf(_disposed, this);

        DeckSlot slot = SlotOf(deck);
        try
        {
            if (preserveMatchingInstances)
                slot.Scheduler.ApplyPreservingInstances(bank.Graph);
            else
                slot.Scheduler.Apply(bank.Graph);
        }
        catch (Exception exception)
        {
            // A bank is user data: compiling it or instantiating an effect can fail, and the show must survive.
            _compiler.Host.Log($"bank '{bank.Id}' rejected, keeping the previous one: {exception.Message}");
            return;
        }

        slot.Matrix.SetRoutes(bank.Graph, _compiler.Registry.All, bank.Sources ?? [], bank.Routes ?? []);
        slot.AppliedGraph = bank.Graph;
        Volatile.Write(ref slot.Graph, bank.Graph);
        Volatile.Write(ref slot.Bank, bank);
        slot.EditsPending = false; // the loaded bank replaces whatever was staged for the old one

        Remember(bank);
    }

    /// <summary>
    /// [Command] Updates canvas positions and node gradients in place when node identities, kinds, effect ids, and
    /// edges match the running deck, avoiding GPU instance teardown or overwriting live scalar/bypass edits.
    /// </summary>
    public bool TryUpdatePositions(Deck deck, SceneGraph positionedGraph)
    {
        ArgumentNullException.ThrowIfNull(positionedGraph);
        ObjectDisposedException.ThrowIf(_disposed, this);

        DeckSlot slot = SlotOf(deck);
        SceneGraph current = Volatile.Read(ref slot.Graph);
        if (!HasIdenticalTopology(current, positionedGraph))
            return false;

        SceneNode[] updatedNodes = new SceneNode[current.Nodes.Count];
        bool anyPositionChanged = false;
        bool anyGradientChanged = false;
        bool anyCustomChanged = false;
        for (int i = 0; i < updatedNodes.Length; i++)
        {
            SceneNode live = current.Nodes[i];
            SceneNode incoming = positionedGraph.Nodes[i];
            CanvasPosition? pos = incoming.Position;
            if (live.Position != pos)
                anyPositionChanged = true;

            bool gradientChanged = !GradientsEqual(live.Gradients, incoming.Gradients);
            if (gradientChanged)
                anyGradientChanged = true;

            bool customChanged = !CustomEqual(live.Custom, incoming.Custom);
            if (customChanged)
                anyCustomChanged = true;

            updatedNodes[i] = live with
            {
                Position = pos,
                Gradients = gradientChanged ? incoming.Gradients : live.Gradients,
                Custom = customChanged ? incoming.Custom : live.Custom,
            };
        }

        // A custom code change needs the control plan recompiled too, which the control-edge update path does.
        if (anyCustomChanged)
            return false;

        if (!anyPositionChanged && !anyGradientChanged)
            return true;

        SceneGraph next = SceneGraph.Create(updatedNodes, current.Edges, current.ControlEdges);
        if (anyGradientChanged)
            ApplyEditsToScheduler(slot, next);

        CommitSlotGraph(slot, next);
        return true;
    }

    /// <summary>
    /// [Command] Rebinds control edges and modulation tables in place when video topology and node ids are unchanged,
    /// preserving live scalar/bypass edits on the running deck while applying canvas positions and node gradients.
    /// </summary>
    public bool TryUpdateControlEdges(Deck deck, SceneGraph updatedGraph)
    {
        ArgumentNullException.ThrowIfNull(updatedGraph);
        ObjectDisposedException.ThrowIf(_disposed, this);

        DeckSlot slot = SlotOf(deck);
        SceneGraph current = Volatile.Read(ref slot.Graph);
        if (!HasIdenticalTopology(current, updatedGraph))
            return false;

        // Preserve live Params/Enabled/Assets on the running deck (same P0-01 safeguard as TryUpdatePositions)
        // so UI structural graphs never revert queued/MIDI edits before syncing the scheduler.
        SceneNode[] mergedNodes = new SceneNode[current.Nodes.Count];
        for (int i = 0; i < mergedNodes.Length; i++)
        {
            SceneNode live = current.Nodes[i];
            SceneNode incoming = updatedGraph.Nodes[i];
            CanvasPosition? pos = incoming.Position ?? live.Position;
            IReadOnlyDictionary<string, GradientValue>? gradients = GradientsEqual(live.Gradients, incoming.Gradients)
                ? live.Gradients
                : incoming.Gradients;
            CustomNodeData? custom = CustomEqual(live.Custom, incoming.Custom)
                ? live.Custom
                : incoming.Custom;
            mergedNodes[i] = live with { Position = pos, Gradients = gradients, Custom = custom };
        }

        SceneGraph next = SceneGraph.Create(mergedNodes, current.Edges, updatedGraph.ControlEdges);
        SceneBank? bank = Volatile.Read(ref slot.Bank);
        slot.Matrix.SetRoutes(
            next,
            _compiler.Registry.All,
            bank?.Sources ?? Array.Empty<ModSource>(),
            bank?.Routes ?? Array.Empty<ModRoute>());

        ApplyEditsToScheduler(slot, next);
        CommitSlotGraph(slot, next);
        return true;
    }

    private static void ApplyEditsToScheduler(DeckSlot slot, SceneGraph next)
    {
        if (!slot.Scheduler.ApplyNodeEdits(next))
            slot.Scheduler.ApplyPreservingInstances(next);
        else
            slot.Matrix.UpdateControlParams(next);
        slot.EditsPending = false;
    }

    private static void CommitSlotGraph(DeckSlot slot, SceneGraph next)
    {
        slot.AppliedGraph = next;
        Volatile.Write(ref slot.Graph, next);
        if (Volatile.Read(ref slot.Bank) is { } bank)
            Volatile.Write(ref slot.Bank, bank with { Graph = next });
    }

    private static bool HasIdenticalTopology(SceneGraph left, SceneGraph right)
    {
        if (left.Nodes.Count != right.Nodes.Count || left.Edges.Count != right.Edges.Count)
            return false;

        for (int i = 0; i < left.Nodes.Count; i++)
        {
            SceneNode a = left.Nodes[i];
            SceneNode b = right.Nodes[i];
            if (!string.Equals(a.InstanceId, b.InstanceId, StringComparison.Ordinal)
                || a.Kind != b.Kind
                || !string.Equals(a.EffectId, b.EffectId, StringComparison.Ordinal)
                || !AssetsEqual(a.Assets, b.Assets))
            {
                return false;
            }
        }

        for (int i = 0; i < left.Edges.Count; i++)
        {
            if (left.Edges[i] != right.Edges[i])
                return false;
        }

        return true;
    }

    private static bool AssetsEqual(IReadOnlyDictionary<string, string>? left, IReadOnlyDictionary<string, string>? right)
    {
        int leftCount = left?.Count ?? 0;
        int rightCount = right?.Count ?? 0;
        if (leftCount != rightCount)
            return false;
        if (leftCount == 0)
            return true;

        foreach (KeyValuePair<string, string> pair in left!)
        {
            if (!right!.TryGetValue(pair.Key, out string? other)
                || !string.Equals(pair.Value, other, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool GradientsEqual(
        IReadOnlyDictionary<string, GradientValue>? left,
        IReadOnlyDictionary<string, GradientValue>? right)
    {
        int leftCount = left?.Count ?? 0;
        int rightCount = right?.Count ?? 0;
        if (leftCount != rightCount)
            return false;
        if (leftCount == 0)
            return true;

        foreach (KeyValuePair<string, GradientValue> pair in left!)
        {
            if (!right!.TryGetValue(pair.Key, out GradientValue? other) || !Equals(pair.Value, other))
                return false;
        }

        return true;
    }

    private static bool CustomEqual(CustomNodeData? left, CustomNodeData? right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left is null || right is null)
            return false;
        if (!string.Equals(left.Code, right.Code, StringComparison.Ordinal)
            || !string.Equals(left.InputName, right.InputName, StringComparison.Ordinal)
            || left.Args.Count != right.Args.Count)
        {
            return false;
        }

        for (int i = 0; i < left.Args.Count; i++)
        {
            if (left.Args[i] != right.Args[i])
                return false;
        }

        return true;
    }

    /// <summary>[Query] The bank last loaded into <paramref name="deck"/>, or null before the first successful load.</summary>
    public SceneBank? BankOf(Deck deck)
    {
        DeckSlot slot = SlotOf(deck);
        return Volatile.Read(ref slot.Bank);
    }

    /// <summary>
    /// [Query] The graph that deck renders — the same node order the scheduler walks, so a node index is an
    /// address. Edits are staged here before <see cref="FlushEdits"/> compiles them.
    /// </summary>
    public SceneGraph GraphOf(Deck deck)
    {
        DeckSlot slot = SlotOf(deck);
        return Volatile.Read(ref slot.Graph);
    }

    /// <summary>
    /// [Command] Installs (or clears, with null) the node-preview hook on both deck schedulers. The hook fires
    /// on the render thread while a deck executes, right after the step wrote its output slot; a sleeping deck
    /// never executes, so it never fires. The caller gates on <see cref="Deck"/> being the edit deck.
    /// </summary>
    public void SetPreviewHook(Action<Deck, string, GpuTextureRef>? hook)
    {
        _a.Scheduler.StepOutputHook = hook is null ? null : (instanceId, texture) => hook(Deck.A, instanceId, texture);
        _b.Scheduler.StepOutputHook = hook is null ? null : (instanceId, texture) => hook(Deck.B, instanceId, texture);
    }

    /// <summary>[Command] Moves the fader; the extremes put the inaudible deck to sleep.</summary>
    public void SetCrossfader(float value)    {
        if (float.IsNaN(value))
            return; // a NaN fader would leave both decks awake at an undefined level

        Volatile.Write(ref _crossfader, Math.Clamp(value, 0f, 1f));
    }

    /// <summary>[Query] True when the fader sits exactly on the other deck and this one is not executed at all.</summary>
    public bool IsSleeping(Deck deck) => deck == Deck.A ? Crossfader >= 1f : Crossfader <= 0f;

    /// <summary>[Query] Deck gain: <c>1 - crossfader</c> for A, <c>crossfader</c> for B.</summary>
    public float LevelFor(Deck deck) => deck == Deck.A ? 1f - Crossfader : Crossfader;

    /// <summary>
    /// [Command] The probe every audio and MIDI route reads (spec §13). One input serves both decks: bands and
    /// controller values are a property of the show, not of the scene on air. Set between frames.
    /// </summary>
    public IModulationInput? Input
    {
        get => _a.Matrix.Input;
        set
        {
            _a.Matrix.Input = value;
            _b.Matrix.Input = value;
        }
    }

    /// <summary>
    /// [Command] Applies one queued command: parameter and bypass edits address the edit deck (staged for
    /// <see cref="FlushEdits"/>), tap tempo the clock, and the transport kinds the fader and the deck choice.
    /// False when the command names nothing this pair can do.
    /// </summary>
    public bool ApplyCommand(in FrameCommand command)
    {
        if (_disposed)
            return false;

        switch (command.Kind)
        {
            case CommandKind.TapTempo:
                _clock.Tap();
                return true;
            case CommandKind.SetCrossfader:
                SetCrossfader(command.Value);
                return true;
            case CommandKind.SelectDeck:
                if (command.Slot is not (0 or 1))
                    return false;
                SetEditDeck(command.Slot == 0 ? Deck.A : Deck.B);
                return true;
            case CommandKind.SelectBank:
                return SelectBank(command.Slot);
            case CommandKind.SetParam:
            case CommandKind.SetBypass:
                return StageEdit(SlotOf(EditDeck), in command);
            default:
                return false;
        }
    }

    /// <summary>[Command] Compiles the staged edits of both decks once for this frame.</summary>
    public void FlushEdits()
    {
        if (_disposed)
            return;

        Flush(_a);
        Flush(_b);
    }

    /// <summary>
    /// [Command] Draws both awake decks into <paramref name="target"/> and returns false when neither produced a
    /// texture. One awake deck writes the target directly; two are blended, port 1 flat, port 2 at the fader level.
    /// </summary>
    public bool Render(in FrameContext ctx, IRenderContext render, ISourceFrameProvider sources, GpuTextureRef target)
    {
        ArgumentNullException.ThrowIfNull(render);
        ArgumentNullException.ThrowIfNull(sources);

        float crossfader = Crossfader;
        bool awakeA = crossfader < 1f;
        bool awakeB = crossfader > 0f;
        IDeckHistoryPort? history = render as IDeckHistoryPort;

        if (awakeA)
            EvaluateDeckControlSafely(_a, Deck.A, in ctx);
        if (awakeB)
            EvaluateDeckControlSafely(_b, Deck.B, in ctx);

        // History is deck-scoped: each deck reads and commits its own ring, and a deck that sleeps frees it.
        // A single awake deck renders straight into the presentation target (no final blit); with both
        // decks awake the merge writes the target and each deck keeps its own temp.
        bool singleDeck = awakeA ^ awakeB;
        GpuTextureRef a = ExecuteDeckSafely(_a, Deck.A, awakeA, history, in ctx, render, sources, target.Width, target.Height,
            singleDeck && awakeA ? target : default);
        GpuTextureRef b = ExecuteDeckSafely(_b, Deck.B, awakeB, history, in ctx, render, sources, target.Width, target.Height,
            singleDeck && awakeB ? target : default);

        if (awakeA && awakeB)
        {
            Span<GpuTextureRef> inputs = stackalloc GpuTextureRef[2];
            int count = 0;
            if (a.IsValid)
                inputs[count++] = a;
            if (b.IsValid)
                inputs[count++] = b;
            if (count == 0)
                return false;

            // A deck with no usable output this frame narrows the span instead of handing Merge a dead texture:
            // the show keeps the deck that can present.
            render.Merge(target, inputs[..count], BlendMode.Normal, crossfader, swapInputs: false);
            return true;
        }

        GpuTextureRef single = awakeA ? a : b;
        if (!single.IsValid)
            return false;

        // A terminal passthrough/source alias hands back a texture other than the target: copy it over.
        if (single.SlotId != target.SlotId)
            render.Blit(single, target);
        return true;
    }

    /// <summary>[Query] Snapshots live primary output values of control nodes on <paramref name="deck"/> for UI meters.</summary>
    public void SnapshotControlOutputs(Deck deck, Dictionary<string, float> destination)
        => SlotOf(deck).Matrix.ControlGraph.SnapshotPrimaryOutputs(destination);

    /// <summary>[Query] Every control output port of the deck, keyed <c>instanceId/portId</c> (inspector routes).</summary>
    public void SnapshotControlPortOutputs(Deck deck, Dictionary<string, float> destination)
        => SlotOf(deck).Matrix.ControlGraph.SnapshotPortOutputs(destination);

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _a.Scheduler.Dispose();
        _b.Scheduler.Dispose();
        _banks.Clear();
    }

    private DeckSlot SlotOf(Deck deck) => deck == Deck.B ? _b : _a;

    private void EvaluateDeckControlSafely(DeckSlot slot, Deck deck, in FrameContext ctx)
    {
        try
        {
            slot.Matrix.EvaluateControlGraph(in ctx);
        }
        catch (Exception exception)
        {
            _compiler.Host.Log($"deck {deck} control graph failed at runtime, keeping previous values: {exception.Message}");
        }
    }

    private GpuTextureRef ExecuteDeckSafely(DeckSlot slot, Deck deck, bool awake, IDeckHistoryPort? history,
        in FrameContext ctx, IRenderContext render, ISourceFrameProvider sources, int width, int height,
        GpuTextureRef outputOverride = default)
    {
        if (!awake)
        {
            history?.ReleaseDeckHistory(deck);
            return default;
        }

        try
        {
            history?.BeginDeckHistory(deck);
            GpuTextureRef output = slot.Scheduler.Execute(in ctx, render, sources, width, height, outputOverride);
            // Commit only when the deck's plan reads history frames: an unconditional commit paid a
            // full-frame copy (and a 16-texture ring) per deck per frame for scenes with no feedback.
            // A plan that drops to zero frees a stale ring left by the previous bank.
            int requiredFrames = slot.Scheduler.Plan.HistoryFramesRequired;
            if (output.IsValid && requiredFrames > 0)
                history?.CommitDeckHistory(deck, output, requiredFrames);
            else if (requiredFrames == 0)
                history?.ReleaseDeckHistory(deck);
            return output;
        }
        catch (Exception exception)
        {
            _compiler.Host.Log($"deck {deck} execution failed at runtime: {exception.Message}");
            return default;
        }
    }

    /// <summary>[Command] Resolves a bank index; a rejected bank keeps the previous one, as <see cref="Load"/> documents.</summary>
    private bool SelectBank(int index)
    {
        if ((uint)index >= (uint)_banks.Count)
            return false;

        Load(EditDeck, _banks[index]);
        return true;
    }

    /// <summary>[Command] Applies a run of parameter/bypass edits: per edit-deck segment, the last value per
    /// (node, parameter) wins and each touched node is cloned and revalidated once — a slider drag or MIDI
    /// burst costs one <see cref="SceneGraph.Create"/> per node per frame instead of one per tick. Structural
    /// commands (bank/deck/fader) break segments, so edits never move across an edit-deck switch.</summary>
    public bool ApplyCommands(ReadOnlySpan<FrameCommand> commands)
    {
        if (_disposed)
            return false;

        bool changed = false;
        int i = 0;
        while (i < commands.Length)
        {
            if (commands[i].Kind is CommandKind.SetParam or CommandKind.SetBypass)
            {
                int segmentStart = i;
                while (i < commands.Length && commands[i].Kind is CommandKind.SetParam or CommandKind.SetBypass)
                    i++;
                changed |= ApplyParamEdits(commands[segmentStart..i]);
            }
            else
            {
                changed |= ApplyCommand(commands[i]);
                i++;
            }
        }

        return changed;
    }

    /// <summary>[Command] Applies only SetParam/SetBypass edits (one edit-deck segment), coalesced per node.</summary>
    public bool ApplyParamEdits(ReadOnlySpan<FrameCommand> edits)
    {
        if (_disposed || edits.IsEmpty)
            return false;

        bool changed = false;
        DeckSlot slot = SlotOf(EditDeck);
        Span<int> seenSlots = stackalloc int[64];
        Span<FrameCommand> gathered = stackalloc FrameCommand[64];
        for (int chunkStart = 0; chunkStart < edits.Length; chunkStart += 64)
        {
            ReadOnlySpan<FrameCommand> chunk = edits.Slice(chunkStart, Math.Min(64, edits.Length - chunkStart));
            int seenCount = 0;
            for (int i = 0; i < chunk.Length; i++)
            {
                int nodeSlot = chunk[i].Slot;
                bool seen = false;
                for (int s = 0; s < seenCount; s++)
                    seen |= seenSlots[s] == nodeSlot;
                if (seen)
                    continue;

                seenSlots[seenCount++] = nodeSlot;
                int gatheredCount = 0;
                for (int j = 0; j < chunk.Length; j++)
                {
                    if (chunk[j].Slot == nodeSlot && !HasLaterSameKey(chunk, j))
                        gathered[gatheredCount++] = chunk[j];
                }

                changed |= StageEdits(slot, gathered[..gatheredCount]);
            }
        }

        return changed;
    }

    private static bool HasLaterSameKey(ReadOnlySpan<FrameCommand> chunk, int index)
    {
        FrameCommand current = chunk[index];
        for (int j = index + 1; j < chunk.Length; j++)
        {
            FrameCommand later = chunk[j];
            if (later.Slot == current.Slot && later.Kind == current.Kind
                && (current.Kind == CommandKind.SetBypass || later.ParamIndex == current.ParamIndex))
                return true;
        }

        return false;
    }

    private bool StageEdit(DeckSlot slot, in FrameCommand command)
    {
        Span<FrameCommand> single = stackalloc FrameCommand[1];
        single[0] = command;
        return StageEdits(slot, single);
    }

    /// <summary>[Command] Stages all edits for one node into a clone and validates the result once.</summary>
    private bool StageEdits(DeckSlot slot, ReadOnlySpan<FrameCommand> edits)
    {
        if (edits.IsEmpty)
            return false;

        SceneGraph graph = slot.Graph;
        IReadOnlyList<SceneNode> nodes = graph.Nodes;
        int nodeSlot = edits[0].Slot;
        if ((uint)nodeSlot >= (uint)nodes.Count)
            return false;

        SceneNode node = nodes[nodeSlot];
        SceneNode edited = node;
        for (int i = 0; i < edits.Length; i++)
        {
            FrameCommand command = edits[i];
            edited = command.Kind == CommandKind.SetBypass
                ? edited with { Enabled = command.Value >= 0.5f }
                : WithParam(edited, command.ParamIndex, command.Value, command.Value2);
        }

        if (edited == node)
            return false;

        SceneNode[] copy = new SceneNode[nodes.Count];
        for (int i = 0; i < copy.Length; i++)
            copy[i] = i == nodeSlot ? edited : nodes[i];

        SceneGraph next;
        try
        {
            next = SceneGraph.Create(copy, graph.Edges, graph.ControlEdges);
        }
        catch (SceneValidationException)
        {
            return false; // an edit that invalidates the graph is dropped: the running scene keeps rendering
        }

        Volatile.Write(ref slot.Graph, next);
        slot.EditsPending = true;
        return true;
    }

    private void Flush(DeckSlot slot)
    {
        if (!slot.EditsPending)
            return;

        slot.EditsPending = false;
        SceneGraph staged = slot.Graph;
        try
        {
            if (!slot.Scheduler.ApplyNodeEdits(staged))
                slot.Scheduler.Apply(staged);
            else
                slot.Matrix.UpdateControlParams(staged);
            slot.AppliedGraph = staged;
        }
        catch (Exception exception)
        {
            // The staged edit cannot render: put the model back on what is actually scheduled, so an address the
            // UI shows always names a live node.
            _compiler.Host.Log($"edit rejected, keeping the previous scene: {exception.Message}");
            Volatile.Write(ref slot.Graph, slot.AppliedGraph);
        }
    }

    private void Remember(SceneBank bank)
    {
        for (int i = 0; i < _banks.Count; i++)
        {
            if (!string.Equals(_banks[i].Id, bank.Id, StringComparison.Ordinal))
                continue;
            _banks[i] = bank; // same identity, refreshed content: the index a playlist holds stays valid
            return;
        }

        _banks.Add(bank);
    }

    /// <summary>
    /// [Query] One node with one uniform slot replaced. <paramref name="slot"/> addresses the node's flattened
    /// declaration slots (Float = 1, Vec2 = 2, ...); a <see cref="float.NaN"/> second value leaves the sibling
    /// component untouched. Same mapping the desktop shell used before the deck split.
    /// </summary>
    private SceneNode WithParam(SceneNode node, int slot, float value, float second)
    {
        if (!float.IsFinite(value) || (!float.IsNaN(second) && !float.IsFinite(second)))
            return node;

        IReadOnlyList<EffectParam>? declaredParams = null;
        if (_compiler.Registry.TryGet(node.EffectId, out IEffect effect))
            declaredParams = effect.Params;
        else if (node.Kind == NodeKind.Output)
            declaredParams = OutputNodeCatalog.Params; // output settings are graph data, not a scheduled effect
        else if (node.Kind.IsControl() && ControlNodeCatalog.TryGet(node.EffectId, out ControlNodeDescriptor? control))
            declaredParams = control.Params;
        else
            return node;

        int first = 0;
        for (int i = 0; i < declaredParams.Count; i++)
        {
            EffectParam declaration = declaredParams[i];
            int width = ParamValue.SlotCountOf(declaration.Type);
            if (width == 0)
                continue; // Texture/Curve carry no uniform slot

            int component = slot - first;
            bool addresses = component >= 0 && component < width;
            first += width;
            if (!addresses)
                continue;

            ParamValue current = node.Params.TryGetValue(declaration.Id, out ParamValue stored)
                ? stored
                : ParamLayout.ToParamValue(declaration.Default);
            ParamValue updated = ReplaceComponent(current, component, value, second, width);
            if (updated == current)
                return node;

            Dictionary<string, ParamValue> parameters = new(node.Params.Count + 1, StringComparer.Ordinal);
            foreach (KeyValuePair<string, ParamValue> pair in node.Params)
                parameters[pair.Key] = pair.Value;
            parameters[declaration.Id] = updated;
            return node with { Params = parameters };
        }

        return node; // the slot addresses nothing this effect declares
    }

    private static ParamValue ReplaceComponent(ParamValue current, int component, float value, float second, int width)
    {
        bool hasSecond = !float.IsNaN(second);
        return component switch
        {
            0 => new ParamValue(value, hasSecond && width > 1 ? second : current.Y, current.Z, current.W),
            1 => new ParamValue(current.X, value, current.Z, current.W),
            2 => new ParamValue(current.X, current.Y, value, current.W),
            _ => new ParamValue(current.X, current.Y, current.Z, value),
        };
    }

    /// <summary>One deck's live state: scheduler, routes, the model the UI edits and the graph actually scheduled.</summary>
    private sealed class DeckSlot
    {
        public DeckSlot(SceneCompiler compiler, ITransportClock clock, string deckTag)
        {
            Scheduler = new GraphScheduler(compiler, deckTag);
            Matrix = new ModulationMatrix(clock, deckTag);
            Scheduler.Modulator = Matrix;
        }

        public GraphScheduler Scheduler { get; }

        public ModulationMatrix Matrix { get; }

        // Published to the UI thread with Volatile; only the render thread writes them.
        public SceneGraph Graph = SceneGraph.Empty;
        public SceneBank? Bank;

        // Render-thread only.
        public SceneGraph AppliedGraph = SceneGraph.Empty;
        public bool EditsPending;
    }
}
