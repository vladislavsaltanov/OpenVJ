using OpenVJ.Control.Banks;
using OpenVJ.Control.Commands;
using OpenVJ.Control.Transport;
using OpenVJ.Core.Modulation;
using OpenVJ.Core.Presets;
using OpenVJ.Core.Scene;
using OpenVJ.Effects;
using OpenVJ.Platform.Contract;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// Desktop adapter over the A/B deck pair: it owns the source table and the bank grid, and hands the render thread
/// one call per frame. No Skia type crosses this seam — the decks talk to <see cref="IRenderContext"/> only — and
/// the shell reaches the engine exclusively through <see cref="ApplyCommand"/> (queued) or <see cref="SetScene"/>
/// (structural), both applied between frames.
/// </summary>
internal sealed class SceneRenderer : ISourceFrameProvider, IDisposable
{
    /// <summary>Capture id the reference scene's "Камера 1" node addresses (spec §5 F1).</summary>
    public const string CameraSourceId = "src.camera.1";

    /// <summary>Capture id the reference scene's "Фон камера" node addresses; one physical capture in this build.</summary>
    public const string BackgroundCameraSourceId = "src.camera.bg";

    /// <summary>Prefix that turns a scene source node's effect id into a decoded file source (spec §9.1).</summary>
    public const string FileSourcePrefix = "src.file:";

    /// <summary>
    /// Fixed source table: a scene addresses a handful of capture ids and <see cref="SetSource"/> fills it at the
    /// frame boundary, so a linear scan over those ids costs less than a dictionary hash and adds no allocation to
    /// the frame path. Ids are literals owned by the shell, hence <c>string.Equals(Ordinal)</c> and no comparer.
    /// </summary>
    private const int SourceCapacity = 64;

    private readonly IEffectHost _host;
    private readonly EffectRegistry _registry;
    private readonly DeckPair _decks;
    private readonly TransportClock _transport;
    private readonly SourceEntry[] _sources = new SourceEntry[SourceCapacity];

    // The bank grid: starter scenes the shell can load, edited in place as the user edits a deck.
    private readonly SceneBank[] _banks;
    private IReadOnlyList<ModSource> _pendingSources = Array.Empty<ModSource>();
    private IReadOnlyList<ModRoute> _pendingRoutes = Array.Empty<ModRoute>();
    private bool _routesPending;
    private bool _bankEditsPendingA;
    private bool _bankEditsPendingB;
    private int _sourceCount;
    private bool _disposed;

    /// <summary>Registry from the shipped catalog; used by the shell that wires no registry of its own.</summary>
    public SceneRenderer(IEngineRenderBackend backend, IEffectHost host)
        : this(backend, host, CatalogRegistry(host))
    {
    }

    /// <summary>
    /// <paramref name="registry"/> is the shell's catalog instance, so a later settings surface reads the same
    /// effect metadata the engine compiled.
    /// </summary>
    public SceneRenderer(IEngineRenderBackend backend, IEffectHost host, EffectRegistry registry)
    {
        // The backend is not driven directly — every GPU call travels through the IRenderContext the loop passes
        // to Render, and the host owns shader compilation — but a scene must never be built against no device.
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(registry);
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _registry = registry;
        _transport = new TransportClock(TimeProvider.System);
        _decks = new DeckPair(new SceneCompiler(registry, host), _transport);

        // Load the grid in slot order so a bank index is a grid index: slot 1 lands on deck A (the one the shell
        // edits), the rest go to deck B, which starts asleep and costs nothing until the fader moves.
        IReadOnlyList<SceneBank> starter = StarterBanks.Create();
        _banks = new SceneBank[StarterBanks.Count];
        for (int i = 0; i < _banks.Length; i++)
        {
            _banks[i] = starter[i];
            _decks.Load(i == 0 ? Deck.A : Deck.B, _banks[i]);
        }
    }

    /// <summary>Default live chain on startup: Камера 1 → Dither → Выход.</summary>
    public static SceneGraph DefaultScene { get; } = CreateDefaultScene();

    /// <summary>
    /// The mockup DAG (docs/reference/main-ui-concept.png): Камера 1 → Glitch, Фон камера → Cut out, both into
    /// Объединение (ports 1, 2), then Smear, then Выход 1.
    /// </summary>
    public static SceneGraph ReferenceScene { get; } = CreateReferenceScene();

    /// <summary>[Query] The single clock every tempo-dependent consumer reads (spec §12.4).</summary>
    public ITransportClock Transport => _transport;

    /// <summary>[Query] Registered catalog declarations so MIDI routing can resolve parameter slots and ranges.</summary>
    public IReadOnlyList<IEffect> Catalog => _registry.All;

    /// <summary>[Query] The bank grid in slot order; the shell lists these and the pads address them by index.</summary>
    public IReadOnlyList<SceneBank> Banks => _banks;

    /// <summary>[Query] The deck the shell edits and the canvas draws.</summary>
    public Deck EditDeck => _decks.EditDeck;

    /// <summary>[Query] A/B fader position, 0 = deck A only.</summary>
    public float Crossfader => _decks.Crossfader;

    /// <summary>
    /// [Command] The probe audio/MIDI routes read (spec §13); the session installs the loopback analyzer before the
    /// first frame, so a band source is live as soon as a bank routes it. One input serves both decks: what the
    /// microphone and the controller say belongs to the show, not to the scene on air.
    /// </summary>
    public void SetModulationInput(IModulationInput? input) => _decks.Input = input;

    /// <summary>[Query] True when the bank grid slot currently loaded on <paramref name="deck"/> is <paramref name="index"/>.</summary>
    public bool IsBankOn(Deck deck, int index)
        => index >= 0 && index < _banks.Length
            && string.Equals(_decks.BankOf(deck)?.Id, _banks[index].Id, StringComparison.Ordinal);

    /// <summary>[Query] Active scene graphs for awake decks; a sleeping deck returns null.</summary>
    public (SceneGraph? DeckA, SceneGraph? DeckB) AwakeGraphs => _decks.AwakeGraphs;

    /// <summary>[Query] The graph running on <paramref name="deck"/> right now.</summary>
    public SceneGraph GraphOf(Deck deck) => _decks.GraphOf(deck);

    /// <summary>
    /// [Command] Forwards the node-preview hook to both decks' schedulers; it fires mid-<see cref="Render"/>
    /// right after a step wrote its output slot, so the pump still sees that node's own pixels before a later
    /// step reuses the slot. The caller gates on the deck being <see cref="EditDeck"/>.
    /// </summary>
    public void SetPreviewHook(Action<Deck, string, GpuTextureRef>? hook) => _decks.SetPreviewHook(hook);

    /// <summary>Source id the palette preview scheduler reads its input frame from (see RenderLoop).</summary>
    public const string PalettePreviewSourceId = "src.palette";

    /// <summary>
    /// [Command] Builds a throwaway one-effect scheduler for the palette hover preview: the current input
    /// texture → <paramref name="effectId"/> at its catalog defaults → output. Render thread only; the caller
    /// owns the scheduler and disposes it when the hover moves on. Null for an unknown effect id.
    /// </summary>
    public GraphScheduler? TryCreateEffectPreviewScheduler(string effectId)
    {
        if (_disposed || string.IsNullOrEmpty(effectId) || !_registry.TryGet(effectId, out _))
            return null;

        GraphScheduler scheduler = new(new SceneCompiler(_registry, _host), "palette");
        try
        {
            scheduler.Apply(SceneGraph.Create(
                [
                    new SceneNode(PalettePreviewSourceId, NodeKind.Source, PalettePreviewSourceId, Enabled: true, SceneNode.EmptyParams),
                    new SceneNode("n_preview_fx", NodeKind.Effect, effectId, Enabled: true, SceneNode.EmptyParams),
                    new SceneNode("n_preview_out", NodeKind.Output, "core.output", Enabled: true, SceneNode.EmptyParams),
                ],
                [
                    new SceneEdge(PalettePreviewSourceId, "n_preview_fx", 0),
                    new SceneEdge("n_preview_fx", "n_preview_out", 0),
                ]));
            return scheduler;
        }
        catch (SceneValidationException)
        {
            scheduler.Dispose();
            return null;
        }
    }

    /// <summary>True when an awake deck asks for the person mask (fx.cutout, fx.bg_replace).</summary>
    public bool RequiresPersonMask => _decks.RequiresPersonMask;

    /// <summary>
    /// [Query] True when an awake deck contains an enabled camera source node. Generator-only and
    /// file-only scenes skip capturing/converting the live source every frame.
    /// </summary>
    public bool RequiresLiveCamera
    {
        get
        {
            (SceneGraph? deckA, SceneGraph? deckB) = _decks.AwakeGraphs;
            return ContainsLiveCameraNode(deckA) || ContainsLiveCameraNode(deckB);
        }
    }

    internal static bool ContainsLiveCameraNode(SceneGraph? graph)
    {
        if (graph is null)
            return false;

        for (int i = 0; i < graph.Nodes.Count; i++)
        {
            SceneNode node = graph.Nodes[i];
            if (node.Kind == NodeKind.Source && node.Enabled
                && (string.Equals(node.EffectId, CameraSourceId, StringComparison.Ordinal)
                    || string.Equals(node.EffectId, BackgroundCameraSourceId, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>[Query] True when the edited deck holds any control node or control cable needing fast UI meters.</summary>
    public bool HasControlNodes => ContainsControlNodes(Graph);

    /// <summary>[Query] Returns true when <paramref name="graph"/> contains a control node or control edge.</summary>
    internal static bool ContainsControlNodes(SceneGraph graph)
    {
        if (graph.ControlEdges.Count > 0)
            return true;

        for (int i = 0; i < graph.Nodes.Count; i++)
        {
            if (graph.Nodes[i].Kind.IsControl())
                return true;
        }

        return false;
    }

    /// <summary>Ring depth the live scene reads; 0 means no node samples history this frame.</summary>
    public int HistoryFramesRequired => _decks.HistoryFramesRequired;

    /// <summary>[Query] Output settings of the bank being edited (resolution/FPS live on its Output node).</summary>
    public OutputSettings OutputSettings => OutputNodeCatalog.Read(_decks.GraphOf(_decks.EditDeck));

    /// <summary>[Query] The scene the panel edits: the graph of the deck being edited, in engine node order.</summary>
    public SceneGraph Graph => _decks.GraphOf(_decks.EditDeck);

    /// <summary>[Query] Source id for a scene node backed by a video file.</summary>
    public static string FileSourceId(string path) => FileSourcePrefix + path;

    /// <summary>[Query] The minimal scene for an imported file: the decoded source wired straight to the output.</summary>
    public static SceneGraph CreateFileScene(string path) => SceneGraph.Create(
        [
            new SceneNode("n_file", NodeKind.Source, FileSourceId(path), true, SceneNode.EmptyParams),
            new SceneNode("n_out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams),
        ],
        [new SceneEdge("n_file", "n_out", 0)]);

    /// <summary>
    /// [Command] Compiles and applies a scene (frame boundary, between frames) as the current bank of the edit deck.
    /// A rejected scene keeps the previous graph running and is logged: a bad preset must not black the show out.
    /// </summary>
    public void SetScene(SceneGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ObjectDisposedException.ThrowIf(_disposed, this);

        SceneGraph current = _decks.GraphOf(_decks.EditDeck);
        if (ControlEdgesEqual(current.ControlEdges, graph.ControlEdges)
            && _decks.TryUpdatePositions(_decks.EditDeck, graph))
        {
            SceneBank positionedBank = CurrentBank() with { Graph = _decks.GraphOf(_decks.EditDeck) };
            Volatile.Write(ref _banks[IndexOf(positionedBank)], positionedBank);
            return;
        }

        if (_decks.TryUpdateControlEdges(_decks.EditDeck, graph))
        {
            SceneBank controlBank = CurrentBank() with { Graph = _decks.GraphOf(_decks.EditDeck) };
            Volatile.Write(ref _banks[IndexOf(controlBank)], controlBank);
            return;
        }

        SceneBank bank = CurrentBank() with { Graph = graph };
        Volatile.Write(ref _banks[IndexOf(bank)], bank);
        _decks.ApplyTopologyEdit(_decks.EditDeck, bank);
        _host.Log($"scene applied: {_decks.GraphOf(_decks.EditDeck).Nodes.Count} nodes on deck {_decks.EditDeck}");
    }

    private static bool ControlEdgesEqual(IReadOnlyList<ControlEdge> left, IReadOnlyList<ControlEdge> right)
    {
        if (left.Count != right.Count)
            return false;
        for (int i = 0; i < left.Count; i++)
        {
            if (left[i] != right[i])
                return false;
        }
        return true;
    }

    /// <summary>
    /// [Query] Snapshots the whole show (all banks, modulation tables, transport BPM and edit-deck graph) into a
    /// <see cref="ScenePreset"/>. Safe to call from the UI thread while the render thread swaps bank records.
    /// </summary>
    public ScenePreset ExportPreset(string id, string title, string? mappingProfile = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);

        PresetBank[] banks = new PresetBank[_banks.Length];
        for (int i = 0; i < _banks.Length; i++)
        {
            SceneBank bank = Volatile.Read(ref _banks[i]);
            banks[i] = new PresetBank(bank.Id, bank.Title, bank.Graph, bank.Sources, bank.Routes);
        }

        SceneBank active = Volatile.Read(ref _banks[0]);
        return new ScenePreset
        {
            Id = id,
            Title = title,
            Graph = Graph,
            Banks = banks,
            Sources = active.Sources ?? Array.Empty<ModSource>(),
            Routes = active.Routes ?? Array.Empty<ModRoute>(),
            Transport = new PresetTransport(_transport.Bpm, _transport.CurrentBeat.BeatsPerBar),
            MappingProfile = mappingProfile,
        };
    }

    /// <summary>
    /// [Command] Frame boundary: restores a deserialized <see cref="ScenePreset"/> onto the bank grid and decks.
    /// </summary>
    public void LoadPreset(ScenePreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (preset.Transport is { } transport)
            _transport.SetBpm(transport.Bpm);

        if (preset.Banks.Count > 0)
        {
            int count = Math.Min(preset.Banks.Count, _banks.Length);
            for (int i = 0; i < count; i++)
            {
                PresetBank source = preset.Banks[i];
                SceneBank bank = new(source.Id, source.Title, source.Graph, source.Sources, source.Routes);
                Volatile.Write(ref _banks[i], bank);
            }

            _decks.Load(Deck.A, Volatile.Read(ref _banks[0]));
            _decks.Load(Deck.B, Volatile.Read(ref _banks[_banks.Length > 1 ? 1 : 0]));
            _host.Log($"preset '{preset.Title}' loaded ({count} banks)");
            return;
        }

        SceneBank updated = CurrentBank() with
        {
            Graph = preset.Graph,
            Sources = preset.Sources,
            Routes = preset.Routes,
        };
        Volatile.Write(ref _banks[IndexOf(updated)], updated);
        _decks.Load(_decks.EditDeck, updated);
        _host.Log($"preset '{preset.Title}' loaded onto deck {_decks.EditDeck}");
    }

    /// <summary>
    /// [Command] Render thread, frame boundary: applies one queued command — parameter, bypass, bank, crossfader,
    /// deck or tap. True when the command changed anything; the loop flushes once per frame, so a slider drag costs
    /// one rebuild per frame, not one per tick.
    /// </summary>
    public bool ApplyCommand(in FrameCommand command)
    {
        if (_disposed)
            return false;

        if (command.Kind == CommandKind.SelectBank)
        {
            // Persist any parameter/bypass edits on the current edit deck before loading another bank.
            FlushEdits();
            return SelectBank(command.Slot);
        }

        if (command.Kind == CommandKind.SelectDeck && (_bankEditsPendingA || _bankEditsPendingB))
            FlushEdits();

        bool changed = _decks.ApplyCommand(in command);
        if (changed && command.Kind is CommandKind.SetParam or CommandKind.SetBypass)
        {
            if (_decks.EditDeck == Deck.B)
                _bankEditsPendingB = true;
            else
                _bankEditsPendingA = true;
        }

        return changed;
    }

    /// <summary>
    /// [Command] Batch form of <see cref="ApplyCommand"/>: parameter/bypass runs are coalesced by the deck pair
    /// (last value per node+parameter, one validation per node), while bank/deck switches still flush pending
    /// edits first. The loop flushes once per frame after the whole batch.
    /// </summary>
    public bool ApplyCommands(ReadOnlySpan<FrameCommand> commands)
    {
        if (_disposed)
            return false;

        bool changed = false;
        int i = 0;
        while (i < commands.Length)
        {
            FrameCommand command = commands[i];
            if (command.Kind is CommandKind.SetParam or CommandKind.SetBypass)
            {
                int segmentStart = i;
                while (i < commands.Length && commands[i].Kind is CommandKind.SetParam or CommandKind.SetBypass)
                    i++;

                if (_decks.ApplyParamEdits(commands[segmentStart..i]))
                {
                    changed = true;
                    if (_decks.EditDeck == Deck.B)
                        _bankEditsPendingB = true;
                    else
                        _bankEditsPendingA = true;
                }

                continue;
            }

            changed |= ApplyCommand(command);
            i++;
        }

        return changed;
    }

    /// <summary>
    /// [Command] Applies the staged edits and the pending modulation routes once, at the frame boundary (render
    /// thread). A route set is a whole immutable list, so the matrix never sees a half-written table.
    /// </summary>
    public void FlushEdits()
    {
        if (_disposed)
            return;

        _decks.FlushEdits();
        PersistDirtyDeck(Deck.A, ref _bankEditsPendingA);
        PersistDirtyDeck(Deck.B, ref _bankEditsPendingB);

        if (!_routesPending)
            return;

        // Sources and routes are bank data: reloading the bank re-binds the matrix in one place, the same way a
        // parameter edit rebuilds the plan at the frame boundary.
        _routesPending = false;
        SceneBank bank = CurrentBank() with { Sources = _pendingSources, Routes = _pendingRoutes };
        Volatile.Write(ref _banks[IndexOf(bank)], bank);
        _decks.Load(_decks.EditDeck, bank);
    }

    private void PersistDirtyDeck(Deck deck, ref bool dirty)
    {
        if (!dirty)
            return;

        dirty = false;
        string? bankId = _decks.BankOf(deck)?.Id;
        int index = bankId is null ? -1 : IndexOf(bankId);
        if (index < 0)
            return;

        SceneBank updated = Volatile.Read(ref _banks[index]) with { Graph = _decks.GraphOf(deck) };
        Volatile.Write(ref _banks[index], updated);
    }

    /// <summary>
    /// [Command] UI thread: replaces the edited deck's modulation table — shared sources plus the routes that read
    /// them, so one source can drive several parameters. Applied at the next frame boundary as one immutable reload;
    /// a route that names an unknown node or parameter is dropped there.
    /// </summary>
    public void SetModulation(IReadOnlyList<ModSource> sources, IReadOnlyList<ModRoute> routes)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(routes);

        Volatile.Write(ref _pendingSources, sources);
        Volatile.Write(ref _pendingRoutes, routes);
        _routesPending = true;
    }

    /// <summary>[Command] Publishes one source texture for the coming frame; an invalid ref means "not producing".</summary>
    public void SetSource(string sourceId, GpuTextureRef texture)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceId);

        for (int i = 0; i < _sourceCount; i++)
        {
            if (!string.Equals(_sources[i].Id, sourceId, StringComparison.Ordinal))
                continue;

            _sources[i] = new SourceEntry(sourceId, texture);
            return;
        }

        if (_sourceCount >= _sources.Length)
            return; // a scene with more sources than the table renders them black, never throws on the frame path

        _sources[_sourceCount++] = new SourceEntry(sourceId, texture);
    }

    /// <summary>
    /// [Command] Draws both awake decks into <paramref name="target"/> and reports whether the frame has a picture.
    /// An invalid target or no usable deck output means "nothing to present": the shell then falls back to its
    /// generator.
    /// </summary>
    public bool Render(in FrameContext ctx, IRenderContext render, GpuTextureRef target)
    {
        ArgumentNullException.ThrowIfNull(render);
        return _decks.Render(in ctx, render, this, target);
    }

    /// <summary>[Query] Populates <paramref name="destination"/> with live primary output levels of control nodes on the edit deck.</summary>
    public void SnapshotControlOutputs(Dictionary<string, float> destination)
        => _decks.SnapshotControlOutputs(_decks.EditDeck, destination);

    /// <summary>[Query] Every control output port of the edited deck, keyed <c>instanceId/portId</c>.</summary>
    public void SnapshotControlPortOutputs(Dictionary<string, float> destination)
        => _decks.SnapshotControlPortOutputs(_decks.EditDeck, destination);

    /// <summary>[Query] Table scan; false for an unknown or non-producing source, which the engine reads as "keep the last frame".</summary>
    bool ISourceFrameProvider.TryGetSource(string sourceId, out GpuTextureRef texture)
    {
        for (int i = 0; i < _sourceCount; i++)
        {
            if (!string.Equals(_sources[i].Id, sourceId, StringComparison.Ordinal))
                continue;

            texture = _sources[i].Texture;
            return texture.IsValid;
        }

        texture = default;
        return false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _decks.Dispose();
        _transport.Dispose();
        Array.Clear(_sources);
        _sourceCount = 0;
    }

    /// <summary>[Command] Loads bank <paramref name="index"/> onto the deck being edited; false when the slot is empty.</summary>
    private bool SelectBank(int index)
    {
        if ((uint)index >= (uint)_banks.Length)
            return false;

        _decks.Load(_decks.EditDeck, _banks[index]);
        return true;
    }

    /// <summary>[Query] The bank record of the slot the edit deck runs, so an edit can be written back into the grid.</summary>
    private SceneBank CurrentBank()
    {
        string id = _decks.BankOf(_decks.EditDeck)?.Id ?? _banks[0].Id;
        int index = IndexOf(id);
        return index >= 0 ? _banks[index] : _banks[0];
    }

    private int IndexOf(SceneBank bank) => IndexOf(bank.Id);

    private int IndexOf(string id)
    {
        for (int i = 0; i < _banks.Length; i++)
        {
            if (string.Equals(_banks[i].Id, id, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    private static SceneGraph CreateDefaultScene() => SceneGraph.Create(
        [
            new SceneNode("n_cam1", NodeKind.Source, CameraSourceId, Enabled: true, SceneNode.EmptyParams),
            new SceneNode("n_dither", NodeKind.Effect, "fx.dither", Enabled: true, SceneNode.EmptyParams),
            new SceneNode("n_out", NodeKind.Output, "core.output", Enabled: true, SceneNode.EmptyParams),
        ],
        [
            new SceneEdge("n_cam1", "n_dither", 0),
            new SceneEdge("n_dither", "n_out", 0),
        ]);

    private static SceneGraph CreateReferenceScene()
    {
        Dictionary<string, ParamValue> mergeParams = new(StringComparer.Ordinal)
        {
            ["blendMode"] = 0f, // BlendMode.Normal
            ["opacity"] = 1f,
            ["swapInputs"] = 0f,
        };

        return SceneGraph.Create(
            [
                new SceneNode("n_cam1", NodeKind.Source, CameraSourceId, Enabled: true, SceneNode.EmptyParams),
                new SceneNode("n_bg", NodeKind.Source, BackgroundCameraSourceId, Enabled: true, SceneNode.EmptyParams),
                new SceneNode("n_glitch", NodeKind.Effect, "fx.rgb_shift", Enabled: true, SceneNode.EmptyParams),
                new SceneNode("n_cutout", NodeKind.Effect, "fx.cutout", Enabled: true, SceneNode.EmptyParams),
                new SceneNode("n_merge", NodeKind.Merge, "core.merge", Enabled: true, mergeParams),
                new SceneNode("n_smear", NodeKind.Effect, "fx.trails", Enabled: true, SceneNode.EmptyParams),
                new SceneNode("n_out", NodeKind.Output, "core.output", Enabled: true, SceneNode.EmptyParams),
            ],
            [
                new SceneEdge("n_cam1", "n_glitch", 0),
                new SceneEdge("n_bg", "n_cutout", 0),
                new SceneEdge("n_glitch", "n_merge", 0),
                new SceneEdge("n_cutout", "n_merge", 1),
                new SceneEdge("n_merge", "n_smear", 0),
                new SceneEdge("n_smear", "n_out", 0),
            ]);
    }

    private static EffectRegistry CatalogRegistry(IEffectHost host)
    {
        ArgumentNullException.ThrowIfNull(host);

        EffectRegistry registry = new();
        foreach (IEffect effect in EffectCatalog.CreateAll(host))
            registry.Register(effect);
        return registry;
    }

    private readonly record struct SourceEntry(string Id, GpuTextureRef Texture);
}
