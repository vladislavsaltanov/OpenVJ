using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using OpenVJ.Control.Commands;
using OpenVJ.Core.Midi;
using OpenVJ.Core.Modulation;
using OpenVJ.Core.Scene;
using OpenVJ.Platform.Contract;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Ui;

/// <summary>One selectable parameter or input port presented when dropping a control cable onto a card.</summary>
public sealed record ControlTargetCandidate(string TargetId, int Component, string Label, bool IsSignalPort);

/// <summary>
/// The DAG panel: lays a scene out by topological rank (sources on the top row, each rank one row below; control
/// nodes on the left when unpinned), draws video and control cables, and opens parameter/cable popovers.
/// </summary>
public sealed class NodeCanvasViewModel : ObservableObject
{
    /// <summary>Card width; two of them plus <see cref="ColumnGap"/> fit the 330 px right column.</summary>
    public const double NodeWidth = 132;

    public const double NodeHeight = 46;

    /// <summary>Vertical distance between two ranks: a compact card plus the cable gap (hover thumbnails float outside cards).</summary>
    public const double RowPitch = NodeHeight + RowGap;

    /// <summary>Diameter of a compact circular <see cref="NodeKind.Reroute"/> waypoint node.</summary>
    public const double RerouteSize = 24;

    /// <summary>Palette preview/drop snap radius; one constant so the highlight promises exactly what the drop does.</summary>
    public const double PaletteSnapDistance = 18d;

    public const double ColumnGap = 16;

    /// <summary>Vertical gap between ranks: room for the arrow head and the merge port label.</summary>
    public const double RowGap = 44;

    public const double Padding = 8;

    /// <summary>Screen-pixel band at a viewport edge where a held drag auto-pans the canvas.</summary>
    public const double EdgePanMargin = 40d;

    /// <summary>Maximum screen-pixel pan per timer tick at the very edge of the viewport.</summary>
    public const double EdgePanMaxStep = 12d;

    /// <summary>Narrowest canvas; wider ranks stretch it instead of clipping the cards.</summary>
    public const double MinimumWidth = 310;

    public const double MinZoom = 0.25;

    public const double MaxZoom = 2.5;

    private readonly Action<FrameCommand> _send;
    private readonly List<IEffect> _catalog = new();
    private SceneGraph _graph = SceneGraph.Empty;
    private NodeParamsViewModel? _params;
    private double _canvasWidth = MinimumWidth;
    private double _canvasHeight;
    private int _addedNodes;
    private double _zoom = 1.0;
    private double _panX;
    private double _panY;
    private bool _hasUserViewport;
    private NodeViewModel? _selected;
    private NodeViewModel? _hoveredNode;
    private EdgeViewModel? _selectedEdge;
    private EdgeViewModel? _hoveredEdge;
    private NodeViewModel? _dragging;
    private double _dragOffsetX;
    private double _dragOffsetY;
    private EdgeViewModel? _pendingEdge;
    private bool _pendingEdgeInvalid;
    private int _gestureDepth;
    private bool _suppressHistory;

    public NodeCanvasViewModel(Action<FrameCommand> send)
    {
        _send = send ?? throw new ArgumentNullException(nameof(send));
        Nodes = new ObservableCollection<NodeViewModel>();
        Edges = Array.Empty<EdgeViewModel>();
        CloseParamsCommand = new RelayCommand(CloseParams);
        ResetZoomCommand = new RelayCommand(() => SetZoom(1.0));
        ResetLayoutCommand = new RelayCommand(ResetLayout);
    }

    /// <summary>
    /// Cards of the current scene. <see cref="Load"/> REPLACES the instance instead of clearing it: an Avalonia
    /// Canvas panel keeps a container it already realised, so mutating the collection in place leaves a stale
    /// card behind after a reload. A new instance raises PropertyChanged and the panel rebuilds cleanly.
    /// </summary>
    public ObservableCollection<NodeViewModel> Nodes { get; private set; }

    public IReadOnlyList<EdgeViewModel> Edges { get; private set; }

    public NodeParamsViewModel? Params
    {
        get => _params;
        private set
        {
            NodeParamsViewModel? previous = _params;
            if (!SetProperty(ref _params, value))
                return;

            previous?.Dispose();
            if (value is not null && ControlPortLevels is not null)
                value.UpdatePortLevels(ControlPortLevels);
            OnPropertyChanged(nameof(IsParamsOpen));
        }
    }

    public bool IsParamsOpen => _params is not null;

    public double CanvasWidth
    {
        get => _canvasWidth;
        private set => SetProperty(ref _canvasWidth, value);
    }

    public double CanvasHeight
    {
        get => _canvasHeight;
        private set => SetProperty(ref _canvasHeight, value);
    }

    /// <summary>The scene the panel draws and the engine runs (same node order, so <see cref="NodeViewModel.Slot"/> is an address).</summary>
    public SceneGraph Graph => _graph;

    public ICommand CloseParamsCommand { get; }

    public ICommand ResetZoomCommand { get; }

    public ICommand ResetLayoutCommand { get; }

    /// <summary>Wired by the shell when the GPU session is up to enter MIDI Learn for a node or parameter.</summary>
    public Action<ControlTarget>? BeginLearnRequested { get; set; }

    /// <summary>Wired by the shell to abort active MIDI Learn (popup close, Esc, repeat click).</summary>
    public Action? CancelLearnRequested { get; set; }

    /// <summary>Wired by the shell to inspect active physical MIDI binding for a target.</summary>
    public Func<ControlTarget, ControlBinding?>? QueryLearnBinding { get; set; }

    /// <summary>Wired by the shell to clear a target's MIDI binding.</summary>
    public Func<ControlTarget, bool>? UnbindLearnRequested { get; set; }

    /// <summary>Wired by the shell to read the router's currently armed Learn target.</summary>
    public Func<ControlTarget?>? GetPendingLearn { get; set; }

    /// <summary>Wired by the shell to pick and open a video file, returning its <c>src.file:&lt;path&gt;</c> id.</summary>
    public Func<Task<string?>>? PickVideoSourceRequested { get; set; }

    /// <summary>Wired by the shell to pick an image/video file for <c>gen.image</c> or <c>gen.video_loop</c>.</summary>
    public Func<string, Task<string?>>? PickAssetFileRequested { get; set; }

    /// <summary>Wired by the shell to supply the active edit deck tag ("A" or "B") for video-loop status keys.</summary>
    public Func<string>? GetEditDeckTag { get; set; }

    /// <summary>Wired by the shell to read the current asset load state from <c>AssetSession</c>.</summary>
    public Func<string, Rendering.AssetStatus?>? QueryAssetStatus { get; set; }

    /// <summary>Wired by the shell to subscribe an inspector sheet to <c>AssetSession.StatusChanged</c>.</summary>
    public Action<Action<string, Rendering.AssetStatus>>? SubscribeAssetStatus { get; set; }

    /// <summary>Wired by the shell to detach an inspector sheet from <c>AssetSession.StatusChanged</c>.</summary>
    public Action<Action<string, Rendering.AssetStatus>>? UnsubscribeAssetStatus { get; set; }

    /// <summary>Wired by the shell to label the Output node's monitor choices with the live display list.</summary>
    public Func<IReadOnlyList<string>>? MonitorLabelsProvider { get; set; }

    /// <summary>Wired by the shell to list active Windows audio endpoints and running processes for audio nodes.</summary>
    public Func<IAudioCaptureCatalog?>? QueryAudioCatalog { get; set; }

    /// <summary>Wired by the shell to query live stream status (<c>""</c> when streaming or localized state text).</summary>
    public Func<string, string>? QueryAudioStreamStatus { get; set; }

    /// <summary>Wired by the shell to copy the live analyzer bands for an audio stream key into a caller buffer.</summary>
    public Func<string, float[], bool>? QueryAudioBands { get; set; }

    /// <summary>Wired by the shell to query the live transport state of an audio-file stream (position/duration/playing).</summary>
    public Func<string, AudioFileState?>? QueryAudioFileState { get; set; }

    /// <summary>[Command] Updates active MIDI Learn badges inside an open parameter sheet.</summary>
    public void NotifyLearnState(ControlTarget? pending) => Params?.RefreshLearnState(pending, QueryLearnBinding);

    /// <summary>Raised when a parameter or bypass edit updates the graph outside a continuous gesture.</summary>
    public event Action<SceneGraph, string?, string?>? GraphEditCommitted;

    /// <summary>Raised when a continuous drag/slider gesture begins so history captures a pre-drag baseline.</summary>
    public event Action<string?>? GestureStarted;

    /// <summary>Raised when a continuous drag/slider gesture finishes.</summary>
    public event Action<SceneGraph, string?>? GestureCommitted;

    /// <summary>Raised when a continuous drag/slider gesture is cancelled.</summary>
    public event Action? GestureCancelled;

    /// <summary>True while a drag/slider gesture transaction is active.</summary>
    public bool IsGestureActive => _gestureDepth > 0;

    /// <summary>True while an Undo/Redo snapshot is being applied so listeners do not re-record it.</summary>
    public bool IsHistorySuppressed => _suppressHistory;

    /// <summary>[Command] Begins an Undo/Redo gesture transaction (supports nested pointer captures safely).</summary>
    public void BeginGraphGesture(string? label = null)
    {
        if (_gestureDepth++ == 0)
            GestureStarted?.Invoke(label);
    }

    /// <summary>[Command] Commits an active Undo/Redo gesture transaction.</summary>
    public void CommitGraphGesture(string? label = null)
    {
        if (_gestureDepth <= 0)
            return;

        if (--_gestureDepth == 0)
            GestureCommitted?.Invoke(_graph, label);
    }

    /// <summary>[Command] Cancels an active Undo/Redo gesture transaction without pushing a history step.</summary>
    public void CancelGraphGesture()
    {
        if (_gestureDepth <= 0)
            return;

        _gestureDepth = 0;
        GestureCancelled?.Invoke();
    }

    /// <summary>
    /// [Command] Restores an Undo/Redo snapshot: updates cards/cables, closes <see cref="Params"/> if the
    /// inspected node or control cable vanished, clears stale selection, and announces the graph without re-recording.
    /// </summary>
    public void ApplyHistorySnapshot(SceneGraph snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        string? inspectedNodeId = Params?.Node?.InstanceId;
        ControlEdge? inspectedEdge = Params is { HasDirectEdges: true } ? Params.DirectEdges[0].Edge : null;
        string? selectedNodeId = Selected?.InstanceId;
        EdgeViewModel? selectedEdge = SelectedEdge;

        _gestureDepth = 0;
        _suppressHistory = true;
        try
        {
            Load(snapshot);

            if (inspectedNodeId is not null && FindNodeView(inspectedNodeId) is { } restoredNode)
            {
                Select(restoredNode);
                OpenParams(restoredNode);
            }
            else if (inspectedEdge is not null && FindEdgeView(inspectedEdge) is { } restoredEdgeView)
            {
                SelectEdge(restoredEdgeView);
                OpenControlEdgeParams(restoredEdgeView);
            }
            else if (selectedNodeId is not null && FindNodeView(selectedNodeId) is { } restoredSelected)
            {
                Select(restoredSelected);
            }
            else if (selectedEdge is not null)
            {
                for (int i = 0; i < Edges.Count; i++)
                {
                    if (Edges[i].SameConnection(selectedEdge))
                    {
                        SelectEdge(Edges[i]);
                        break;
                    }
                }
            }

            SceneChanged?.Invoke(snapshot);
        }
        finally
        {
            _suppressHistory = false;
        }
    }

    private EdgeViewModel? FindEdgeView(ControlEdge edge)
    {
        for (int i = 0; i < Edges.Count; i++)
        {
            EdgeViewModel candidate = Edges[i];
            if (candidate.IsControl
                && candidate.TargetComponent == edge.TargetComponent
                && string.Equals(candidate.FromId, edge.FromInstanceId, StringComparison.Ordinal)
                && string.Equals(candidate.FromPortId, edge.FromPortId, StringComparison.Ordinal)
                && string.Equals(candidate.ToId, edge.ToInstanceId, StringComparison.Ordinal)
                && string.Equals(candidate.ToTargetId, edge.ToTargetId, StringComparison.Ordinal))
            {
                return candidate;
            }
        }
        return null;
    }

    /// <summary>Raised on every structural edit with the graph the engine must run next.</summary>
    public event Action<SceneGraph>? SceneChanged;

    /// <summary>Raised when a freshly loaded or reset graph wants the viewport centered if not user-panned.</summary>
    public event Action? ViewFitRequested;

    /// <summary>True once the user manually panned or zoomed, preventing unexpected auto-recenter.</summary>
    public bool HasCustomViewport => _hasUserViewport;

    /// <summary>Catalog effects registered with the canvas.</summary>
    public IReadOnlyList<IEffect> Catalog => _catalog;

    /// <summary>[Command] Takes the catalog the session registered, so gears appear once the effects are known.</summary>
    public void SetCatalog(IReadOnlyList<IEffect> effects)
    {
        ArgumentNullException.ThrowIfNull(effects);

        _catalog.Clear();
        _catalog.AddRange(effects);
        CloseParams();
        Load(_graph); // re-derives which cards have parameters
    }

    /// <summary>[Command] Redraws the panel for a scene the engine actually runs.</summary>
    public void Load(SceneGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);

        _dragging = null;
        PendingEdge = null;
        PendingEdgeInvalid = false;
        Selected = null;
        HoveredNode = null;
        SelectedEdge = null;
        HoveredEdge = null;
        _graph = graph;
        CloseParams();
        Nodes = new ObservableCollection<NodeViewModel>();
        OnPropertyChanged(nameof(Nodes));
        if (Environment.GetEnvironmentVariable("OPENVJ_PROBE_UI") is not null)
            Console.WriteLine($"[canvas] {graph.Nodes.Count} nodes: {string.Join(", ", System.Linq.Enumerable.Select(graph.Nodes, n => n.InstanceId + "/" + n.EffectId))}");
        if (graph.Nodes.Count == 0)
        {
            Edges = Array.Empty<EdgeViewModel>();
            OnPropertyChanged(nameof(Edges));
            CanvasHeight = 2 * Padding;
            PreviewRequestsChanged?.Invoke();
            return;
        }

        int[] ranks = ComputeRanks(graph);
        int rows = 0;
        int unpinnedControlCount = 0;
        for (int i = 0; i < ranks.Length; i++)
        {
            if (graph.Nodes[i].Kind.IsControl())
            {
                if (graph.Nodes[i].Position is null)
                    unpinnedControlCount++;
                continue;
            }
            rows = Math.Max(rows, ranks[i] + 1);
        }

        int[] perRow = new int[rows];
        for (int i = 0; i < ranks.Length; i++)
        {
            if (!graph.Nodes[i].Kind.IsControl())
                perRow[ranks[i]]++;
        }

        double widest = 0;
        for (int row = 0; row < rows; row++)
            widest = Math.Max(widest, RowWidth(perRow[row]));

        double controlColumnOffset = unpinnedControlCount > 0 ? NodeWidth + ColumnGap : 0d;
        double inner = Math.Max(MinimumWidth - 2 * Padding, widest);
        double width = inner + 2 * Padding + controlColumnOffset;
        double height = rows > 0
            ? 2 * Padding + rows * NodeHeight + (rows - 1) * RowGap
            : 2 * Padding;

        int[] placed = new int[rows];
        int controlPlaced = 0;
        for (int i = 0; i < graph.Nodes.Count; i++)
        {
            SceneNode node = graph.Nodes[i];
            double x;
            double y;
            if (node.Position is { } pinned)
            {
                x = pinned.X;
                y = pinned.Y;
            }
            else if (node.Kind.IsControl())
            {
                x = Padding;
                y = Padding + controlPlaced * (NodeHeight + RowGap * 0.6);
                controlPlaced++;
            }
            else
            {
                int rank = ranks[i];
                double rowWidth = RowWidth(perRow[rank]);
                double left = Padding + controlColumnOffset + (inner - rowWidth) / 2d;
                x = left + placed[rank] * (NodeWidth + ColumnGap);
                y = Padding + rank * RowPitch;
                placed[rank]++;
            }

            IEffect? effect = Find(node.EffectId);
            bool hasParams = effect is not null
                || node.Kind == NodeKind.Output // output settings (resolution/FPS) ride on the terminal node
                || (node.Kind.IsControl() && ControlNodeCatalog.TryGet(node.EffectId, out _));
            PortKind? rerouteDomain = node.Kind == NodeKind.Reroute
                ? ResolveRerouteDomain(graph, node.InstanceId)
                : null;
            IReadOnlyList<ExposedParamPinSpec> exposedPins = BuildExposedPinSpecs(node, effect, graph.ControlEdges);
            NodeViewModel card = new(i, node, NodeLabels.For(node, TitleOf), hasParams, _send, OpenParams, SyncNodeBypass,
                (id, muted) => SetViewportMute(id, muted), rerouteDomain, exposedPins, effect?.InputPorts,
                NodeDescriptions.For(node, DescriptionOf))
            {
                X = x,
                Y = y,
            };

            // The canvas grows with the cards it actually built: a preview band or a tall pin stack can exceed
            // the nominal row geometry, and a clipped card is worse than a slightly larger canvas.
            width = Math.Max(width, x + card.Width + Padding);
            height = Math.Max(height, y + card.Height + Padding);
            Nodes.Add(card);
        }

        Edges = BuildEdges(graph);
        OnPropertyChanged(nameof(Edges));
        CanvasWidth = width;
        CanvasHeight = height;
        PreviewRequestsChanged?.Invoke();
        if (!_hasUserViewport)
            ViewFitRequested?.Invoke();
    }

    /// <summary>
    /// [Command] Inserts a catalog effect just before the output (palette click), redraws and announces the new
    /// graph. A rejected edit keeps the current scene: a click must never leave the canvas and the engine out of step.
    /// </summary>
    public SceneGraph AddEffect(IEffect effect)
    {
        ArgumentNullException.ThrowIfNull(effect);

        SceneNode node = new(NextInstanceId(), NodeKind.Effect, effect.Id, Enabled: true, SceneNode.EmptyParams, null);
        SceneGraph updated;
        try
        {
            updated = SceneEdit.InsertBeforeOutput(_graph, node);
        }
        catch (SceneValidationException)
        {
            return _graph; // degenerate graph (no output node): the palette click does nothing, the show goes on
        }

        Load(PinMissingPositions(updated));
        SceneChanged?.Invoke(_graph);
        return _graph;
    }

    /// <summary>
    /// [Command] Appends a catalog effect at the palette drop point with no cables (a drop off the wire).
    /// </summary>
    public SceneGraph AddEffectStandalone(IEffect effect, double x, double y)
    {
        ArgumentNullException.ThrowIfNull(effect);
        try
        {
            return AddStandaloneNode(NodeKind.Effect, effect.Id, SceneNode.EmptyParams, x, y);
        }
        catch (SceneValidationException)
        {
            return _graph; // a drop must never throw out of the drag handler
        }
    }

    /// <summary>[Command] Opens the <c>⚙</c> popover for one card.</summary>
    public void OpenParams(NodeViewModel node)
    {
        ArgumentNullException.ThrowIfNull(node);

        List<ControlEdge> incoming = new();
        for (int i = 0; i < _graph.ControlEdges.Count; i++)
        {
            if (string.Equals(_graph.ControlEdges[i].ToInstanceId, node.InstanceId, StringComparison.Ordinal))
                incoming.Add(_graph.ControlEdges[i]);
        }

        Dictionary<string, ControlSourceInfo> sources = new(_graph.Nodes.Count, StringComparer.Ordinal);
        for (int i = 0; i < _graph.Nodes.Count; i++)
        {
            SceneNode source = _graph.Nodes[i];
            sources[source.InstanceId] = new ControlSourceInfo(source.InstanceId, source.EffectId,
                source.Params ?? SceneNode.EmptyParams);
        }

        Params = new NodeParamsViewModel(
            node,
            Find(node.EffectId),
            _send,
            CloseParams,
            BeginLearnRequested,
            CancelLearnRequested,
            QueryLearnBinding,
            UnbindLearnRequested,
            GetPendingLearn,
            newId => ChangeSourceNode(node.InstanceId, newId),
            PickVideoSourceRequested,
            () => RemoveNodeById(node.InstanceId),
            (paramId, value) => SyncNodeParam(node.InstanceId, paramId, value),
            incoming,
            ResolveNodeTitle,
            UpdateControlEdge,
            DeleteControlEdge,
            sources,
            monitorLabels: MonitorLabelsProvider?.Invoke(),
            pickAsset: PickAssetFileRequested,
            setNodeAsset: path => SetNodeAsset(node.InstanceId, path),
            deckTag: GetEditDeckTag?.Invoke() ?? "A",
            queryAssetStatus: QueryAssetStatus,
            subscribeAssetStatus: SubscribeAssetStatus,
            unsubscribeAssetStatus: UnsubscribeAssetStatus,
            audioCatalog: QueryAudioCatalog?.Invoke(),
            queryAudioStatus: QueryAudioStreamStatus,
            setAudioTarget: target => SetAudioTargetAsset(node.InstanceId, target),
            exposedParams: FindGraphNode(_graph, node.InstanceId)?.ExposedParams,
            onTogglePin: (paramId, exposed) => ToggleExposedParam(node.InstanceId, paramId, exposed),
            beginGesture: BeginGraphGesture,
            commitGesture: CommitGraphGesture,
            cancelGesture: CancelGraphGesture,
            onGradientChanged: (paramId, grad) => SyncNodeGradient(node.InstanceId, paramId, grad),
            onCustomChanged: custom => SyncNodeCustom(node.InstanceId, custom),
            resolveAudioStreamKey: ResolveAudioStreamKeyForNode,
            readSpectrumBands: QueryAudioBands,
            queryAudioFileState: QueryAudioFileState);
    }

    /// <summary>[Query] Effective analyzer stream key for a node, following wired spectrum cables with priority.</summary>
    private string? ResolveAudioStreamKeyForNode(string nodeId)
        => ResolveAudioStreamKey(_graph, GetEditDeckTag?.Invoke() ?? "A", nodeId, 0);

    private static string? ResolveAudioStreamKey(SceneGraph graph, string deckTag, string nodeId, int depth)
    {
        if (depth > graph.Nodes.Count)
            return null;

        SceneNode? node = FindGraphNode(graph, nodeId);
        if (node is null)
            return null;

        if (node.Kind == NodeKind.Reroute)
        {
            for (int i = 0; i < graph.ControlEdges.Count; i++)
            {
                ControlEdge edge = graph.ControlEdges[i];
                if (!edge.Bypass
                    && string.Equals(edge.ToInstanceId, nodeId, StringComparison.Ordinal)
                    && string.Equals(edge.ToTargetId, SceneGraph.RerouteInputPortId, StringComparison.Ordinal))
                {
                    return ResolveAudioStreamKey(graph, deckTag, edge.FromInstanceId, depth + 1);
                }
            }
            return null;
        }

        if (node.Kind == NodeKind.Source
            || ControlNodeCatalog.IsVideoAudioProducer(node)
            || string.Equals(node.EffectId, ControlNodeCatalog.AudioFileId, StringComparison.Ordinal))
        {
            return AudioStreamKey.ResolveOwnStreamKey(deckTag, node);
        }

        if (node.EffectId is ControlNodeCatalog.AudioInId or ControlNodeCatalog.AudioExtractId
            or ControlNodeCatalog.AudioReactId or ControlNodeCatalog.BeatReactId)
        {
            for (int i = 0; i < graph.ControlEdges.Count; i++)
            {
                ControlEdge edge = graph.ControlEdges[i];
                if (!edge.Bypass
                    && string.Equals(edge.ToInstanceId, nodeId, StringComparison.Ordinal)
                    && string.Equals(edge.ToTargetId, "spectrum", StringComparison.Ordinal))
                {
                    return ResolveAudioStreamKey(graph, deckTag, edge.FromInstanceId, depth + 1);
                }
            }

            AudioSourceMode mode = AudioStreamKey.ResolveMode(node);
            if (mode == AudioSourceMode.FromNode)
                return null;
            return AudioStreamKey.ResolveOwnStreamKey(deckTag, node);
        }

        return null;
    }

    /// <summary>[Command] Opens the parameter popover for one control cable.</summary>
    public void OpenControlEdgeParams(EdgeViewModel edge)
    {
        ArgumentNullException.ThrowIfNull(edge);
        if (!edge.IsControl)
            return;

        for (int i = 0; i < _graph.ControlEdges.Count; i++)
        {
            ControlEdge candidate = _graph.ControlEdges[i];
            if (candidate.TargetComponent == edge.TargetComponent
                && string.Equals(candidate.FromInstanceId, edge.FromId, StringComparison.Ordinal)
                && string.Equals(candidate.FromPortId, edge.FromPortId, StringComparison.Ordinal)
                && string.Equals(candidate.ToInstanceId, edge.ToId, StringComparison.Ordinal)
                && string.Equals(candidate.ToTargetId, edge.ToTargetId, StringComparison.Ordinal))
            {
                Params = NodeParamsViewModel.ForControlEdge(
                    candidate,
                    ResolveNodeTitle(candidate.FromInstanceId),
                    ResolveNodeTitle(candidate.ToInstanceId),
                    CloseParams,
                    UpdateControlEdge,
                    DeleteControlEdge,
                    SourceInfoOf(candidate.FromInstanceId),
                    BeginGraphGesture,
                    CommitGraphGesture,
                    CancelGraphGesture);
                return;
            }
        }
    }

    public void CloseParams()
    {
        CancelLearnRequested?.Invoke();
        Params = null;
    }

    /// <summary>[Command] Creates a new modular control node (<c>ctrl.sine</c>, <c>ctrl.audio_in</c>, etc.) at <paramref name="x"/>,<paramref name="y"/>.</summary>
    public SceneGraph AddControlNode(string controlEffectId, double x = double.NaN, double y = double.NaN)
    {
        ArgumentException.ThrowIfNullOrEmpty(controlEffectId);
        if (!ControlNodeCatalog.TryGet(controlEffectId, out ControlNodeDescriptor? desc))
            return _graph;

        return AddStandaloneNode(desc.Kind, desc.Id, ControlNodeCatalog.DefaultParamsFor(desc.Id), x, y);
    }

    /// <summary>[Command] Creates a standalone <see cref="NodeKind.Reroute"/> waypoint centered at (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public SceneGraph AddRerouteNode(double x = double.NaN, double y = double.NaN)
    {
        SceneGraph baseGraph = PinMissingPositions(_graph);
        double px = double.IsFinite(x) ? x - RerouteSize / 2d : Padding;
        double py = double.IsFinite(y) ? y - RerouteSize / 2d : Padding;
        SceneNode added = new(NextInstanceId(), NodeKind.Reroute, SceneGraph.RerouteEffectId, Enabled: true,
            SceneNode.EmptyParams, new CanvasPosition((float)px, (float)py));
        SceneGraph updated = SceneEdit.AppendNode(baseGraph, added);
        Load(updated);
        SceneChanged?.Invoke(updated);
        return updated;
    }

    /// <summary>[Command] Splits a video or control cable by inserting a <see cref="NodeKind.Reroute"/> at (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public bool InsertRerouteOnEdge(EdgeViewModel edge, double x, double y)
    {
        ArgumentNullException.ThrowIfNull(edge);
        if (edge.FromId.Length == 0 || edge.ToId.Length == 0)
            return false;

        SceneGraph baseGraph = PinMissingPositions(_graph);
        double px = double.IsFinite(x) ? x - RerouteSize / 2d : Padding;
        double py = double.IsFinite(y) ? y - RerouteSize / 2d : Padding;
        SceneNode reroute = new(NextInstanceId(), NodeKind.Reroute, SceneGraph.RerouteEffectId, Enabled: true,
            SceneNode.EmptyParams, new CanvasPosition((float)px, (float)py));

        SceneGraph updated;
        try
        {
            if (!edge.IsControl)
            {
                updated = SceneEdit.InsertOnEdge(baseGraph, edge.FromId, edge.ToId, edge.ToPort, reroute);
            }
            else
            {
                ControlEdge? target = FindMatchingControlEdge(baseGraph, edge);
                if (target is null)
                    return false;
                updated = SceneEdit.InsertRerouteOnControlEdge(baseGraph, target, reroute);
            }
        }
        catch (SceneValidationException)
        {
            return false;
        }

        Load(updated);
        SceneChanged?.Invoke(updated);
        return true;
    }

    /// <summary>
    /// [Query] Instance ids the preview store must keep a slot for: only the hovered video node (its thumbnail
    /// is captured and shown on hover only). Empty when nothing previewable is hovered; the window forwards it
    /// to the session on every <see cref="PreviewRequestsChanged"/>.
    /// </summary>
    public IReadOnlyList<string> PreviewRequests
        => _hoveredNode is { CanPreview: true } hovered ? [hovered.InstanceId] : [];

    /// <summary>Raised after a <see cref="Load"/> or a hover change so the window can republish <see cref="PreviewRequests"/>.</summary>
    public event Action? PreviewRequestsChanged;

    /// <summary>
    /// [Command] UI tick: copies newer thumbnails into the cards. Returns how many cards actually changed, so a
    /// quiet graph costs one dictionary probe per card and nothing else.
    /// </summary>
    internal int RefreshPreviews(Rendering.NodePreviewStore store)
    {
        ArgumentNullException.ThrowIfNull(store);

        int updated = 0;
        for (int i = 0; i < Nodes.Count; i++)
        {
            if (Nodes[i].UpdatePreview(store))
                updated++;
        }

        return updated;
    }

    /// <summary>[Command] Updates live meter levels on control node cards from a metrics snapshot.</summary>
    public void UpdateControlLevels(IReadOnlyDictionary<string, float>? levels)    {
        if (levels is null || levels.Count == 0)
            return;

        for (int i = 0; i < Nodes.Count; i++)
        {
            NodeViewModel node = Nodes[i];
            if (!node.IsControlNode)
                continue;
            if (levels.TryGetValue(node.InstanceId, out float value))
                node.LiveSignal = value;
        }
    }

    /// <summary>[Command] Updates live Output audio VU telemetry on <see cref="NodeKind.Output"/> cards.</summary>
    public void UpdateOutputAudioLevel(float meterLevel, float db)
    {
        for (int i = 0; i < Nodes.Count; i++)
        {
            if (Nodes[i].Kind == NodeKind.Output)
                Nodes[i].UpdateOutputAudio(meterLevel, db);
        }
    }

    /// <summary>
    /// [Command] Latest per-port control telemetry (<c>instanceId/portId</c>). Stored until the inspector
    /// wiring in the modulation-visuals slice reads it; the popup forwards it to its route view models.
    /// </summary>
    public IReadOnlyDictionary<string, float>? ControlPortLevels { get; private set; }

    /// <summary>[Command] Updates the per-port telemetry snapshot; ignored while no inspector is open.</summary>
    public void UpdateControlPortLevels(IReadOnlyDictionary<string, float>? levels)
    {
        ControlPortLevels = levels;
        Params?.UpdatePortLevels(levels);
    }

    /// <summary>[Query] Snapshot of one graph node for the route preview, or null when it left the graph.</summary>
    private ControlSourceInfo? SourceInfoOf(string instanceId)
    {
        for (int i = 0; i < _graph.Nodes.Count; i++)
        {
            SceneNode node = _graph.Nodes[i];
            if (string.Equals(node.InstanceId, instanceId, StringComparison.Ordinal))
                return new ControlSourceInfo(node.InstanceId, node.EffectId, node.Params ?? SceneNode.EmptyParams);
        }

        return null;
    }

    /// <summary>[Command] Creates a new media source node at <paramref name="x"/>,<paramref name="y"/>.</summary>
    public SceneGraph AddSourceNode(string sourceEffectId, double x = double.NaN, double y = double.NaN)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceEffectId);
        return AddStandaloneNode(NodeKind.Source, sourceEffectId, SceneNode.EmptyParams, x, y);
    }

    /// <summary>[Command] Creates a new 4-input merge compositor node.</summary>
    public SceneGraph AddMergeNode(double x = double.NaN, double y = double.NaN)
        => AddStandaloneNode(NodeKind.Merge, "core.merge", DefaultMergeParams(), x, y);

    private static Dictionary<string, ParamValue> DefaultMergeParams() => new(StringComparer.Ordinal)
    {
        ["blendMode"] = 0f,
        ["opacity"] = 1f,
        ["swapInputs"] = 0f,
    };

    /// <summary>[Command] Creates a new output sink node.</summary>
    public SceneGraph AddOutputNode(double x = double.NaN, double y = double.NaN)
        => AddStandaloneNode(NodeKind.Output, "core.output", SceneNode.EmptyParams, x, y);

    /// <summary>[Command] Replaces a source node's media origin (camera 1, camera 2, or video file).</summary>
    public bool ChangeSourceNode(string instanceId, string newSourceEffectId)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        ArgumentException.ThrowIfNullOrEmpty(newSourceEffectId);

        SceneGraph pinnedBase = PinMissingPositions(_graph);
        SceneNode[] copy = new SceneNode[pinnedBase.Nodes.Count];
        bool changed = false;
        for (int i = 0; i < copy.Length; i++)
        {
            SceneNode node = pinnedBase.Nodes[i];
            if (node.Kind == NodeKind.Source
                && string.Equals(node.InstanceId, instanceId, StringComparison.Ordinal)
                && !string.Equals(node.EffectId, newSourceEffectId, StringComparison.Ordinal))
            {
                copy[i] = node with { EffectId = newSourceEffectId };
                changed = true;
            }
            else
            {
                copy[i] = node;
            }
        }

        if (!changed)
            return false;

        SceneGraph updated = SceneGraph.Create(copy, pinnedBase.Edges, pinnedBase.ControlEdges);
        Load(updated);
        SceneChanged?.Invoke(updated);
        return true;
    }

    /// <summary>
    /// [Command] Binds or clears a node's <c>path</c> asset in <see cref="SceneNode.Assets"/> while preserving all
    /// parameters, video cables and <see cref="ControlEdge"/> modulation routes, and keeps its inspector open.
    /// </summary>
    public bool SetNodeAsset(string instanceId, string? path)
        => SetNodeAssetEntry(instanceId, AssetPathKey.PathParamId, path);

    /// <summary>
    /// [Command] Binds or clears a node's <c>audioTarget</c> device/process selection in <see cref="SceneNode.Assets"/>.
    /// </summary>
    public bool SetAudioTargetAsset(string instanceId, string? target)
        => SetNodeAssetEntry(instanceId, AudioStreamKey.TargetAssetKey, target);

    /// <summary>
    /// [Command] Sets or clears per-node viewport monitor mute (<see cref="AudioStreamKey.ViewportMuteAssetKey"/>)
    /// while leaving Output/recording audio untouched.
    /// </summary>
    public bool SetViewportMute(string instanceId, bool muted)
        => SetNodeAssetEntry(instanceId, AudioStreamKey.ViewportMuteAssetKey, muted ? "1" : null);

    private bool SetNodeAssetEntry(string instanceId, string assetKey, string? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);

        SceneGraph pinnedBase = PinMissingPositions(_graph);
        SceneNode[] copy = new SceneNode[pinnedBase.Nodes.Count];
        bool changed = false;
        for (int i = 0; i < copy.Length; i++)
        {
            SceneNode node = pinnedBase.Nodes[i];
            if (!string.Equals(node.InstanceId, instanceId, StringComparison.Ordinal))
            {
                copy[i] = node;
                continue;
            }

            IReadOnlyDictionary<string, string>? nextAssets;
            if (string.IsNullOrWhiteSpace(value))
            {
                if (node.Assets is null || node.Assets.Count == 0 || !node.Assets.ContainsKey(assetKey))
                {
                    copy[i] = node;
                    continue;
                }

                Dictionary<string, string> trimmed = new(node.Assets, StringComparer.Ordinal);
                trimmed.Remove(assetKey);
                nextAssets = trimmed.Count == 0 ? SceneNode.EmptyAssets : trimmed;
            }
            else
            {
                string trimmedValue = value.Trim();
                if (string.Equals(node.AssetOf(assetKey), trimmedValue, StringComparison.Ordinal))
                {
                    copy[i] = node;
                    continue;
                }

                Dictionary<string, string> next = node.Assets is null
                    ? new Dictionary<string, string>(1, StringComparer.Ordinal)
                    : new Dictionary<string, string>(node.Assets, StringComparer.Ordinal);
                next[assetKey] = trimmedValue;
                nextAssets = next;
            }

            copy[i] = node with { Assets = nextAssets };
            changed = true;
        }

        if (!changed)
            return false;

        bool wasOpenForTarget = Params is { Node: { } inspected }
            && string.Equals(inspected.InstanceId, instanceId, StringComparison.Ordinal);

        SceneGraph updated = SceneGraph.Create(copy, pinnedBase.Edges, pinnedBase.ControlEdges);
        Load(updated);
        SceneChanged?.Invoke(updated);

        if (wasOpenForTarget && FindNodeView(instanceId) is { } reopened)
        {
            Select(reopened);
            OpenParams(reopened);
        }

        return true;
    }

    /// <summary>[Command] Pins or unpins a parameter socket on a node card without closing its open inspector.</summary>
    public bool ToggleExposedParam(string instanceId, string paramId, bool exposed)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        ArgumentException.ThrowIfNullOrEmpty(paramId);

        SceneGraph baseGraph = PinMissingPositions(_graph);
        SceneGraph updated = SceneEdit.SetParamExposed(baseGraph, instanceId, paramId, exposed);
        if (ReferenceEquals(updated, baseGraph))
            return false;

        NodeParamsViewModel? openParams = Params;
        bool wasSelected = string.Equals(Selected?.InstanceId, instanceId, StringComparison.Ordinal);

        // Temporarily detach Params so Load doesn't dispose the open inspector while refreshing card pin geometry.
        _params = null;
        Load(updated);
        _params = openParams;
        OnPropertyChanged(nameof(Params));
        OnPropertyChanged(nameof(IsParamsOpen));

        if (wasSelected && FindNodeView(instanceId) is { } restoredSelected)
            Select(restoredSelected);

        SceneChanged?.Invoke(updated);
        return true;
    }

    /// <summary>[Command] Removes any node by instance id cleanly without moving siblings; reroutes bridge their chain.</summary>
    public bool RemoveNodeById(string instanceId)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);

        SceneGraph baseGraph = PinMissingPositions(_graph);
        SceneGraph updated = SceneEdit.RemoveRerouteReconnecting(baseGraph, instanceId);
        if (ReferenceEquals(updated, _graph) || updated.Nodes.Count == baseGraph.Nodes.Count)
            return false;

        CloseParams();
        Select(null);
        Load(updated);
        SceneChanged?.Invoke(updated);
        return true;
    }

    private SceneGraph AddStandaloneNode(NodeKind kind, string effectId, IReadOnlyDictionary<string, ParamValue> parameters,
        double x, double y)
    {
        SceneGraph baseGraph = PinMissingPositions(_graph);
        double px = double.IsFinite(x) ? x - NodeWidth / 2d : Padding;
        double py = double.IsFinite(y) ? y - NodeHeight / 2d : Padding;
        SceneNode added = new(NextInstanceId(), kind, effectId, Enabled: true, parameters, new CanvasPosition((float)px, (float)py));

        SceneGraph updated = SceneEdit.AppendNode(baseGraph, added);
        Load(updated);
        SceneChanged?.Invoke(updated);
        return updated;
    }

    /// <summary>
    /// [Query] Longest-path rank per node: a source is rank 0, an effect sits one row below its deepest producer.
    /// Nodes the walk never reaches (a cycle this build does not create) keep rank 0 rather than throwing.
    /// </summary>
    public static int[] ComputeRanks(SceneGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);

        IReadOnlyList<SceneNode> nodes = graph.Nodes;
        int count = nodes.Count;
        int[] ranks = new int[count];
        if (count == 0)
            return ranks;

        Dictionary<string, int> indexById = new(count, StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
            indexById[nodes[i].InstanceId] = i;

        List<int>[] outgoing = new List<int>[count];
        int[] inDegree = new int[count];
        for (int i = 0; i < count; i++)
            outgoing[i] = new List<int>();

        for (int i = 0; i < graph.Edges.Count; i++)
        {
            SceneEdge edge = graph.Edges[i];
            if (!indexById.TryGetValue(edge.FromInstanceId, out int from)
                || !indexById.TryGetValue(edge.ToInstanceId, out int to))
                continue;

            outgoing[from].Add(to);
            inDegree[to]++;
        }

        Queue<int> ready = new();
        for (int i = 0; i < count; i++)
        {
            if (inDegree[i] == 0)
                ready.Enqueue(i);
        }

        while (ready.Count > 0)
        {
            int current = ready.Dequeue();
            foreach (int next in outgoing[current])
            {
                if (ranks[current] + 1 > ranks[next])
                    ranks[next] = ranks[current] + 1;
                if (--inDegree[next] == 0)
                    ready.Enqueue(next);
            }
        }

        return ranks;
    }

    private static double RowWidth(int nodesInRow) => nodesInRow <= 0
        ? 0
        : nodesInRow * NodeWidth + (nodesInRow - 1) * ColumnGap;

    // [Query] Cables in canvas space: tail at the producer's bottom edge, head at the consumer's top edge. Port
    // labels exist only where the contract numbers the inputs, i.e. on a merge.
    private IReadOnlyList<EdgeViewModel> BuildEdges(SceneGraph graph)
    {
        List<EdgeViewModel> edges = new(graph.Edges.Count + graph.ControlEdges.Count);
        for (int i = 0; i < graph.Edges.Count; i++)
        {
            SceneEdge edge = graph.Edges[i];
            NodeViewModel? from = FindNodeView(edge.FromInstanceId);
            NodeViewModel? to = FindNodeView(edge.ToInstanceId);
            if (from is null || to is null)
                continue;

            string? label = to.GetVideoInputLabel(edge.ToPort);
            double toX = to.GetVideoInputCenterX(edge.ToPort);
            edges.Add(new EdgeViewModel(
                from.X + from.Width / 2d, from.Y + from.Height,
                toX, to.Y,
                label, edge.FromInstanceId, edge.ToInstanceId, edge.ToPort));
        }

        Dictionary<string, int> incomingCountByNode = new(StringComparer.Ordinal);
        Dictionary<(string NodeId, string PinKey), int> paramFanTotal = new();
        for (int i = 0; i < graph.ControlEdges.Count; i++)
        {
            ControlEdge cEdge = graph.ControlEdges[i];
            NodeViewModel? to = FindNodeView(cEdge.ToInstanceId);
            if (to is null)
                continue;

            incomingCountByNode[to.InstanceId] = incomingCountByNode.GetValueOrDefault(to.InstanceId) + 1;
            if (!IsControlSignalPort(to, cEdge.ToTargetId))
            {
                string pinKey = to.HasExposedPin(cEdge.ToTargetId) ? cEdge.ToTargetId : "__param__";
                (string, string) bucket = (to.InstanceId, pinKey);
                paramFanTotal[bucket] = paramFanTotal.GetValueOrDefault(bucket) + 1;
            }
        }

        for (int n = 0; n < Nodes.Count; n++)
            Nodes[n].IncomingControlCount = incomingCountByNode.GetValueOrDefault(Nodes[n].InstanceId);

        Dictionary<(string NodeId, string PinKey), int> paramFanIndex = new();
        for (int i = 0; i < graph.ControlEdges.Count; i++)
        {
            ControlEdge cEdge = graph.ControlEdges[i];
            NodeViewModel? from = FindNodeView(cEdge.FromInstanceId);
            NodeViewModel? to = FindNodeView(cEdge.ToInstanceId);
            if (from is null || to is null)
                continue;

            double x1 = from.X + from.Width;
            double y1 = from.ControlOutputSceneY(cEdge.FromPortId);
            double x2 = to.X;
            bool isSignalPort = IsControlSignalPort(to, cEdge.ToTargetId);
            bool hasExposedPin = !isSignalPort && to.HasExposedPin(cEdge.ToTargetId);
            string pinKey = hasExposedPin ? cEdge.ToTargetId : "__param__";
            double y2 = isSignalPort
                ? to.ControlInputSceneY(cEdge.ToTargetId)
                : to.ControlInputSceneY(pinKey);

            double labelT = 0.72;
            double labelOffsetY = 0d;
            if (!isSignalPort)
            {
                (string, string) bucket = (to.InstanceId, pinKey);
                int total = paramFanTotal.GetValueOrDefault(bucket);
                if (total > 1)
                {
                    int slot = paramFanIndex.GetValueOrDefault(bucket);
                    paramFanIndex[bucket] = slot + 1;
                    double centered = slot - (total - 1) / 2.0;
                    double maxFan = Math.Min(hasExposedPin ? 5.0 : 12.0, (total - 1) * (hasExposedPin ? 2.5 : 4.0));
                    double stepY = (maxFan * 2.0) / (total - 1);
                    y2 += centered * stepY;
                    labelT = 0.64 + (slot % 2) * 0.11;
                    labelOffsetY = centered * 14.0;
                }
            }

            PortKind kind = ResolveControlOutputKind(graph, cEdge.FromInstanceId, cEdge.FromPortId);
            string label = to.IsReroute
                ? string.Empty
                : (isSignalPort
                    ? cEdge.ToTargetId
                    : hasExposedPin
                        ? $"×{cEdge.Amount.ToString("0.##", CultureInfo.InvariantCulture)}"
                        : $"{cEdge.ToTargetId} ×{cEdge.Amount.ToString("0.##", CultureInfo.InvariantCulture)}");

            edges.Add(new EdgeViewModel(
                x1, y1, x2, y2, label,
                cEdge.FromInstanceId, cEdge.ToInstanceId, toPort: 0,
                isControl: true, fromPortId: cEdge.FromPortId, toTargetId: cEdge.ToTargetId,
                targetComponent: cEdge.TargetComponent, signalKind: kind, bypass: cEdge.Bypass,
                labelT: labelT, labelOffsetY: labelOffsetY));
        }

        return edges;
    }

    private static bool IsControlSignalPort(NodeViewModel to, string targetId)
        => (to.IsControlNode
            && ControlNodeCatalog.TryGet(to.EffectId, out ControlNodeDescriptor? toDesc)
            && toDesc.FindInput(targetId) is not null)
            || (to.IsReroute && string.Equals(targetId, SceneGraph.RerouteInputPortId, StringComparison.Ordinal));

    private NodeViewModel? FindNodeView(string instanceId)
    {
        for (int n = 0; n < Nodes.Count; n++)
        {
            if (string.Equals(Nodes[n].InstanceId, instanceId, StringComparison.Ordinal))
                return Nodes[n];
        }
        return null;
    }

    private static PortKind ResolveControlOutputKind(SceneGraph graph, string nodeId, string portId)
    {
        string currentId = nodeId;
        string currentPort = portId;
        int hops = 0;
        while (hops++ <= graph.Nodes.Count)
        {
            SceneNode? node = FindGraphNode(graph, currentId);
            if (node is null)
                return PortKind.Scalar;

            if (node.Kind == NodeKind.Reroute)
            {
                ControlEdge? incoming = null;
                for (int i = 0; i < graph.ControlEdges.Count; i++)
                {
                    if (string.Equals(graph.ControlEdges[i].ToInstanceId, currentId, StringComparison.Ordinal))
                    {
                        incoming = graph.ControlEdges[i];
                        break;
                    }
                }
                if (incoming is null)
                    return PortKind.Scalar;
                currentId = incoming.FromInstanceId;
                currentPort = incoming.FromPortId;
                continue;
            }

            if (node.Kind == NodeKind.Source || ControlNodeCatalog.IsVideoAudioProducer(node))
            {
                for (int i = 0; i < ControlNodeCatalog.SourceAudioOutputs.Count; i++)
                {
                    if (string.Equals(ControlNodeCatalog.SourceAudioOutputs[i].Id, currentPort, StringComparison.Ordinal))
                        return ControlNodeCatalog.SourceAudioOutputs[i].Kind;
                }
                return PortKind.Scalar;
            }

            if (ControlNodeCatalog.TryGet(node.EffectId, out ControlNodeDescriptor? desc)
                && desc.FindOutput(currentPort) is { } outPort)
            {
                return outPort.Kind;
            }
            return PortKind.Scalar;
        }

        return PortKind.Scalar;
    }

    private static PortKind? ResolveRerouteDomain(SceneGraph graph, string rerouteId)
    {
        string currentId = rerouteId;
        int hops = 0;
        while (hops++ <= graph.Nodes.Count)
        {
            bool hasVideoIn = false;
            for (int i = 0; i < graph.Edges.Count; i++)
            {
                if (string.Equals(graph.Edges[i].ToInstanceId, currentId, StringComparison.Ordinal))
                {
                    hasVideoIn = true;
                    break;
                }
            }
            if (hasVideoIn)
                return PortKind.Video;

            ControlEdge? controlIn = null;
            for (int i = 0; i < graph.ControlEdges.Count; i++)
            {
                if (string.Equals(graph.ControlEdges[i].ToInstanceId, currentId, StringComparison.Ordinal))
                {
                    controlIn = graph.ControlEdges[i];
                    break;
                }
            }
            if (controlIn is null)
                return null;

            SceneNode? upstream = FindGraphNode(graph, controlIn.FromInstanceId);
            if (upstream is null)
                return null;
            if (upstream.Kind != NodeKind.Reroute)
                return ResolveControlOutputKind(graph, controlIn.FromInstanceId, controlIn.FromPortId);
            currentId = upstream.InstanceId;
        }

        return null;
    }

    private static SceneNode? FindGraphNode(SceneGraph graph, string instanceId)
    {
        for (int i = 0; i < graph.Nodes.Count; i++)
        {
            if (string.Equals(graph.Nodes[i].InstanceId, instanceId, StringComparison.Ordinal))
                return graph.Nodes[i];
        }
        return null;
    }

    private static ControlEdge? FindMatchingControlEdge(SceneGraph graph, EdgeViewModel edge)
    {
        for (int i = 0; i < graph.ControlEdges.Count; i++)
        {
            ControlEdge candidate = graph.ControlEdges[i];
            if (candidate.TargetComponent == edge.TargetComponent
                && string.Equals(candidate.FromInstanceId, edge.FromId, StringComparison.Ordinal)
                && string.Equals(candidate.FromPortId, edge.FromPortId, StringComparison.Ordinal)
                && string.Equals(candidate.ToInstanceId, edge.ToId, StringComparison.Ordinal)
                && string.Equals(candidate.ToTargetId, edge.ToTargetId, StringComparison.Ordinal))
            {
                return candidate;
            }
        }
        return null;
    }

    /// <summary>[Query] Canvas zoom; the view applies it via <c>ScaleTransform</c> + <c>TranslateTransform</c>.</summary>
    public double Zoom
    {
        get => _zoom;
        private set
        {
            if (!SetProperty(ref _zoom, value))
                return;
            OnPropertyChanged(nameof(ZoomText));
        }
    }

    public double PanX
    {
        get => _panX;
        private set => SetProperty(ref _panX, value);
    }

    public double PanY
    {
        get => _panY;
        private set => SetProperty(ref _panY, value);
    }

    public string ZoomText => ((int)Math.Round(_zoom * 100)).ToString(CultureInfo.InvariantCulture) + "%";

    /// <summary>[Query] Card the last click selected; Delete removes it.</summary>
    public NodeViewModel? Selected
    {
        get => _selected;
        private set
        {
            if (SetProperty(ref _selected, value))
                OnPropertyChanged(nameof(ActiveNodeId));
        }
    }

    /// <summary>[Query] Card currently under the pointer; drives cable focus highlighting.</summary>
    public NodeViewModel? HoveredNode
    {
        get => _hoveredNode;
        private set
        {
            if (SetProperty(ref _hoveredNode, value))
                OnPropertyChanged(nameof(ActiveNodeId));
        }
    }

    /// <summary>[Query] Instance id of the hovered or selected node whose cables should be highlighted.</summary>
    public string? ActiveNodeId => _hoveredNode?.InstanceId ?? _selected?.InstanceId;

    /// <summary>
    /// [Command] Updates the hovered card: drives cable focus highlighting, the node's hover thumbnail, and
    /// the single-id preview request the render thread captures.
    /// </summary>
    public void SetHoveredNode(NodeViewModel? node)
    {
        // While a card is being dragged its pointer is captured and the card races the pointer; hover-out
        // events would flicker the thumbnail (and rebuild the preview store slot). Keep the dragged card
        // hovered until the drag ends.
        if (node is null && _dragging is not null && ReferenceEquals(_dragging, _hoveredNode))
            return;

        NodeViewModel? previous = _hoveredNode;
        if (ReferenceEquals(previous, node))
            return;

        HoveredNode = node;
        if (previous is not null)
            previous.IsHovered = false;
        if (node is not null)
            node.IsHovered = true;
        PreviewRequestsChanged?.Invoke();
    }

    /// <summary>[Query] Cable the last click selected; Delete disconnects it.</summary>
    public EdgeViewModel? SelectedEdge
    {
        get => _selectedEdge;
        private set => SetProperty(ref _selectedEdge, value);
    }

    /// <summary>[Query] Cable currently under the pointer for hover highlight and right-click disconnect.</summary>
    public EdgeViewModel? HoveredEdge
    {
        get => _hoveredEdge;
        private set => SetProperty(ref _hoveredEdge, value);
    }

    /// <summary>[Query] Cable being dragged from an output dot, drawn by <see cref="EdgeLayer"/>.</summary>
    public EdgeViewModel? PendingEdge
    {
        get => _pendingEdge;
        private set => SetProperty(ref _pendingEdge, value);
    }

    /// <summary>[Query] True when the cable in flight would close a cycle: the canvas paints it red.</summary>
    public bool PendingEdgeInvalid
    {
        get => _pendingEdgeInvalid;
        private set => SetProperty(ref _pendingEdgeInvalid, value);
    }

    /// <summary>[Command] Clamps zoom to 0.25..2.5 without moving the pan origin.</summary>
    public void SetZoom(double zoom) => Zoom = Math.Clamp(zoom, MinZoom, MaxZoom);

    /// <summary>[Command] Zooms smoothly around a viewport-local cursor point so that point stays pinned on screen.</summary>
    public void ZoomAt(double targetZoom, double pivotScreenX, double pivotScreenY)
    {
        _hasUserViewport = true;
        double oldZoom = Zoom;
        double clamped = Math.Clamp(targetZoom, MinZoom, MaxZoom);
        if (Math.Abs(clamped - oldZoom) < 1e-6)
            return;

        double scale = clamped / oldZoom;
        PanX = pivotScreenX - (pivotScreenX - PanX) * scale;
        PanY = pivotScreenY - (pivotScreenY - PanY) * scale;
        Zoom = clamped;
    }

    /// <summary>[Command] Pans the canvas viewport by a screen-pixel delta.</summary>
    public void PanBy(double deltaScreenX, double deltaScreenY)
    {
        if (!double.IsFinite(deltaScreenX) || !double.IsFinite(deltaScreenY))
            return;

        _hasUserViewport = true;
        PanX += deltaScreenX;
        PanY += deltaScreenY;
    }

    /// <summary>[Query] True while a card drag is in flight (edge auto-pan keeps the card under the pointer).</summary>
    public bool IsDraggingNode => _dragging is not null;

    /// <summary>
    /// [Command] One auto-pan tick for a cable drag: pans when the pointer sits in the viewport edge band and keeps
    /// the cable head on that same screen point. Returns true when the viewport moved.
    /// </summary>
    public bool PanCableAtEdge(double screenX, double screenY, double viewportWidth, double viewportHeight)
    {
        if (PendingEdge is null || !TryEdgePanDelta(screenX, screenY, viewportWidth, viewportHeight, out double dx, out double dy))
            return false;

        PanBy(dx, dy);
        (double x, double y) = ScreenToScene(screenX, screenY);
        DragCable(x, y, NodeAt(x, y), null);
        return true;
    }

    /// <summary>
    /// [Command] One auto-pan tick for a card drag: pans when the pointer sits in the viewport edge band and drags
    /// the card to the same screen point. Returns true when the viewport moved.
    /// </summary>
    public bool PanNodeAtEdge(double screenX, double screenY, double viewportWidth, double viewportHeight)
    {
        if (_dragging is null || !TryEdgePanDelta(screenX, screenY, viewportWidth, viewportHeight, out double dx, out double dy))
            return false;

        PanBy(dx, dy);
        (double x, double y) = ScreenToScene(screenX, screenY);
        DragTo(x, y);
        return true;
    }

    private static bool TryEdgePanDelta(
        double screenX, double screenY, double viewportWidth, double viewportHeight, out double dx, out double dy)
    {
        dx = 0d;
        dy = 0d;
        if (!double.IsFinite(screenX) || !double.IsFinite(screenY) || viewportWidth <= 1d || viewportHeight <= 1d)
            return false;

        dx = EdgePanVelocity(screenX, viewportWidth);
        dy = EdgePanVelocity(screenY, viewportHeight);
        return dx != 0d || dy != 0d;
    }

    // Positive pans content away from the near edge: left/top edge reveals lower coordinates, right/bottom edge
    // reveals higher coordinates. Linear acceleration from zero at the band edge to EdgePanMaxStep at the border.
    private static double EdgePanVelocity(double position, double size)
    {
        if (position < EdgePanMargin)
            return EdgePanMaxStep * Math.Clamp((EdgePanMargin - position) / EdgePanMargin, 0d, 1d);
        double farSide = size - position;
        if (farSide < EdgePanMargin)
            return -EdgePanMaxStep * Math.Clamp((EdgePanMargin - farSide) / EdgePanMargin, 0d, 1d);
        return 0d;
    }

    /// <summary>[Query] Converts viewport screen pixels to scene canvas coordinates.</summary>
    public (double X, double Y) ScreenToScene(double screenX, double screenY)
        => ((screenX - PanX) / Zoom, (screenY - PanY) / Zoom);

    /// <summary>[Command] Frames every node cleanly inside the visible canvas viewport (TouchDesigner 'H' gesture).</summary>
    public void FitToView(double viewportWidth, double viewportHeight)
    {
        _hasUserViewport = false;
        if (viewportWidth <= 1 || viewportHeight <= 1 || Nodes.Count == 0)
        {
            PanX = 0;
            PanY = 0;
            Zoom = 1.0;
            return;
        }

        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;
        for (int i = 0; i < Nodes.Count; i++)
        {
            NodeViewModel n = Nodes[i];
            minX = Math.Min(minX, n.X);
            minY = Math.Min(minY, n.Y);
            maxX = Math.Max(maxX, n.X + n.Width);
            maxY = Math.Max(maxY, n.Y + n.Height);
        }

        double contentW = Math.Max(1, maxX - minX);
        double contentH = Math.Max(1, maxY - minY);
        const double SideMargin = 20.0;
        const double TopHudInset = 38.0;
        double availW = Math.Max(40, viewportWidth - 2 * SideMargin);
        double availH = Math.Max(40, viewportHeight - TopHudInset - SideMargin);
        double fitZoom = Math.Clamp(Math.Min(availW / contentW, availH / contentH), MinZoom, 1.0);

        Zoom = fitZoom;
        PanX = (viewportWidth - contentW * fitZoom) / 2.0 - minX * fitZoom;
        PanY = TopHudInset + Math.Max(0.0, (viewportHeight - TopHudInset - contentH * fitZoom) / 2.0) - minY * fitZoom;
    }

    /// <summary>[Command] Unpins every manually moved node and restores the automatic topological tree layout.</summary>
    public void ResetLayout()
    {
        _hasUserViewport = false;
        if (_graph.Nodes.Count == 0)
            return;

        bool anyPinned = false;
        SceneNode[] unpinned = new SceneNode[_graph.Nodes.Count];
        for (int i = 0; i < unpinned.Length; i++)
        {
            SceneNode node = _graph.Nodes[i];
            if (node.Position is not null)
                anyPinned = true;
            unpinned[i] = node.Position is null ? node : node with { Position = null };
        }

        if (!anyPinned)
        {
            ViewFitRequested?.Invoke();
            return;
        }

        SceneGraph updated = SceneGraph.Create(unpinned, _graph.Edges, _graph.ControlEdges);
        Load(updated);
        SceneChanged?.Invoke(updated);
    }

    /// <summary>[Command] Selects one card (or clears the selection with null).</summary>
    public void Select(NodeViewModel? node)
    {
        if (node is not null)
            SelectedEdge = null;

        if (ReferenceEquals(_selected, node))
            return;

        if (_selected is not null)
            _selected.IsSelected = false;
        Selected = node;
        if (node is not null)
            node.IsSelected = true;
    }

    /// <summary>[Command] Selects a cable for Delete-to-cut, clearing any node selection.</summary>
    public void SelectEdge(EdgeViewModel? edge)
    {
        if (edge is not null && _selected is not null)
        {
            _selected.IsSelected = false;
            Selected = null;
        }

        SelectedEdge = edge;
    }

    /// <summary>[Command] Updates hovered cable feedback in scene coordinates.</summary>
    public EdgeViewModel? UpdateHoverEdge(double x, double y, double maxDistance = 10d, bool videoOnly = false)
    {
        EdgeViewModel? hit = HitTestEdge(x, y, maxDistance, videoOnly);
        if (hit is null && HoveredEdge is null)
            return null;
        if (hit is not null && hit.SameConnection(HoveredEdge))
            return hit;

        HoveredEdge = hit;
        return hit;
    }

    /// <summary>[Query] Nearest real cable within <paramref name="maxDistance"/> scene px; palette paths pass videoOnly to skip dashed control cables.</summary>
    public EdgeViewModel? HitTestEdge(double x, double y, double maxDistance = 10d, bool videoOnly = false)
    {
        EdgeViewModel? nearest = null;
        double best = maxDistance;
        IReadOnlyList<EdgeViewModel> edges = Edges;
        for (int i = 0; i < edges.Count; i++)
        {
            if (edges[i].FromId.Length == 0)
                continue;
            if (videoOnly && edges[i].IsControl)
                continue;
            double d = edges[i].DistanceTo(x, y);
            if (d < best)
            {
                best = d;
                nearest = edges[i];
            }
        }

        return nearest;
    }

    /// <summary>
    /// [Query] Card covering a scene point, if any. Palette drops consult it so an over-card drop goes
    /// standalone even when the drag event source never resolves to a card.
    /// </summary>
    public NodeViewModel? NodeAt(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y))
            return null;

        for (int i = 0; i < Nodes.Count; i++)
        {
            NodeViewModel node = Nodes[i];
            if (x >= node.X && x <= node.X + node.Width && y >= node.Y && y <= node.Y + node.Height)
                return node;
        }

        return null;
    }

    /// <summary>True while a palette drag owns the hover highlight, so pointer-move hover must not overwrite it.</summary>
    public bool IsPaletteDragOver { get; private set; }

    /// <summary>[Command] Palette drag over the canvas: preview the splice the drop would make; a card clears it.</summary>
    public void UpdatePaletteDrag(double x, double y, bool overCard)
    {
        IsPaletteDragOver = true;
        if (overCard || NodeAt(x, y) is not null)
        {
            UpdateHoverEdge(double.NaN, double.NaN);
            return;
        }

        UpdateHoverEdge(x, y, PaletteSnapDistance, videoOnly: true);
    }

    /// <summary>[Command] Palette drag left the canvas or was cancelled: clear the preview and its guard.</summary>
    public void EndPaletteDrag()
    {
        IsPaletteDragOver = false;
        UpdateHoverEdge(double.NaN, double.NaN);
    }

    /// <summary>[Command] Cuts an existing video or control cable and emits the updated graph.</summary>
    public bool DisconnectEdge(EdgeViewModel edge)
    {
        ArgumentNullException.ThrowIfNull(edge);
        if (edge.FromId.Length == 0)
            return false;

        SceneGraph updated = edge.IsControl
            ? SceneEdit.DisconnectControl(_graph, edge.FromId, edge.FromPortId, edge.ToId, edge.ToTargetId, edge.TargetComponent)
            : SceneEdit.Disconnect(_graph, edge.FromId, edge.ToId, edge.ToPort);
        if (ReferenceEquals(updated, _graph))
            return false;

        Load(PinMissingPositions(updated));
        SceneChanged?.Invoke(updated);
        return true;
    }

    /// <summary>[Command] Starts a card drag; the pointer position is already in scene coordinates.</summary>
    public void BeginDrag(NodeViewModel node, double x, double y)
    {
        ArgumentNullException.ThrowIfNull(node);

        Select(node);
        BeginGraphGesture("Перемещение ноды");
        _dragging = node;
        _dragOffsetX = x - node.X;
        _dragOffsetY = y - node.Y;
    }

    /// <summary>[Command] Moves the dragged card in unbounded scene space; previews splice targets.</summary>
    public void DragTo(double x, double y)
    {
        if (_dragging is null)
            return;

        _dragging.X = x - _dragOffsetX;
        _dragging.Y = y - _dragOffsetY;
        Edges = BuildEdges(_graph);
        OnPropertyChanged(nameof(Edges));
        if (_dragging.Kind == NodeKind.Effect)
            HoveredEdge = FindSpliceTarget(_dragging, x, y);
    }

    /// <summary>
    /// [Command] Ends a card drag. Dropping an effect ON a cable re-orders the chain; anywhere else pins the new
    /// card position without triggering an unrequested layout reflow.
    /// </summary>
    public void EndDrag(double x, double y)
    {
        NodeViewModel? node = _dragging;
        _dragging = null;
        HoveredEdge = null;
        if (node is null)
        {
            CancelGraphGesture();
            return;
        }

        if (TrySplice(node, x, y))
        {
            CommitGraphGesture("Вставка в кабель");
            return;
        }

        SceneGraph updated;
        try
        {
            updated = SceneEdit.MoveNode(_graph, node.InstanceId, node.X, node.Y);
        }
        catch (SceneValidationException)
        {
            CancelGraphGesture();
            return; // a rejected pin keeps the running scene; the card stays where the pointer left it
        }

        if (ReferenceEquals(updated, _graph))
        {
            CancelGraphGesture();
            return;
        }

        // Keep card view models intact on pure move so open popovers and pointer state stay smooth.
        _graph = updated;
        SceneNode? moved = null;
        for (int i = 0; i < updated.Nodes.Count; i++)
        {
            if (string.Equals(updated.Nodes[i].InstanceId, node.InstanceId, StringComparison.Ordinal))
            {
                moved = updated.Nodes[i];
                break;
            }
        }

        if (moved?.Position is { } pinned)
        {
            node.X = pinned.X;
            node.Y = pinned.Y;
        }

        Edges = BuildEdges(_graph);
        OnPropertyChanged(nameof(Edges));
        CanvasWidth = Math.Max(CanvasWidth, node.X + NodeWidth + Padding);
        CanvasHeight = Math.Max(CanvasHeight, node.Y + NodeHeight + Padding);
        SceneChanged?.Invoke(updated);
        CommitGraphGesture("Перемещение ноды");
    }

    private EdgeViewModel? FindSpliceTarget(NodeViewModel node, double x, double y)
    {
        if (node.Kind != NodeKind.Effect)
            return null;

        const double SnapDistance = 16d;
        EdgeViewModel? target = null;
        double best = SnapDistance;
        IReadOnlyList<EdgeViewModel> edges = Edges;
        for (int i = 0; i < edges.Count; i++)
        {
            if (edges[i].FromId.Length == 0)
                continue;
            // A cable that already touches this node cannot receive it: that is the cycle the splice would make.
            if (string.Equals(edges[i].FromId, node.InstanceId, StringComparison.Ordinal)
                || string.Equals(edges[i].ToId, node.InstanceId, StringComparison.Ordinal))
                continue;

            double distance = edges[i].DistanceTo(x, y);
            if (distance >= best)
                continue;
            best = distance;
            target = edges[i];
        }

        return target;
    }

    /// <summary>
    /// [Command] Re-order gesture: an effect dropped within snap distance of a cable is removed from its place and
    /// spliced into that cable. False when there is no cable under the pointer or the splice would be invalid.
    /// </summary>
    private bool TrySplice(NodeViewModel node, double x, double y)
    {
        EdgeViewModel? target = FindSpliceTarget(node, x, y);
        if (target is null)
            return false;

        SceneNode? spliced = null;
        IReadOnlyList<SceneNode> nodes = _graph.Nodes;
        for (int i = 0; i < nodes.Count; i++)
        {
            if (string.Equals(nodes[i].InstanceId, node.InstanceId, StringComparison.Ordinal))
                spliced = nodes[i] with { Position = new CanvasPosition((float)node.X, (float)node.Y) };
        }

        if (spliced is null)
            return false;

        SceneGraph pinnedBase = PinMissingPositions(_graph);
        SceneGraph updated;
        try
        {
            SceneGraph without = SceneEdit.RemoveNode(pinnedBase, node.InstanceId);
            updated = SceneEdit.InsertOnEdge(without, target.FromId, target.ToId, target.ToPort, spliced);
        }
        catch (SceneValidationException)
        {
            return false;
        }

        if (ReferenceEquals(updated, _graph))
            return false;

        Load(PinMissingPositions(updated));
        SceneChanged?.Invoke(updated);
        return true;
    }

    /// <summary>[Command] Cancels a drag and puts the card back where the scene says it is.</summary>
    public void CancelDrag()
    {
        if (_dragging is null)
        {
            CancelGraphGesture();
            return;
        }

        _dragging = null;
        HoveredEdge = null;
        CancelGraphGesture();
        Load(_graph);
    }

    /// <summary>[Command] Starts a video cable drag from a card's bottom output dot.</summary>
    public void BeginCable(NodeViewModel from)
    {
        ArgumentNullException.ThrowIfNull(from);

        PendingEdge = new EdgeViewModel(from.X + from.Width / 2d, from.Y + from.Height,
            from.X + from.Width / 2d, from.Y + from.Height + 1, fromId: from.InstanceId);
        PendingEdgeInvalid = false;
    }

    /// <summary>[Command] Starts a control cable drag from a control node's right-edge output dot.</summary>
    public void BeginControlCable(NodeViewModel from, string fromPortId, PortKind signalKind)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentException.ThrowIfNullOrEmpty(fromPortId);

        double startX = from.X + from.Width;
        double startY = from.ControlOutputSceneY(fromPortId);
        PendingEdge = new EdgeViewModel(startX, startY, startX + 1, startY,
            fromId: from.InstanceId, isControl: true, fromPortId: fromPortId, signalKind: signalKind);
        PendingEdgeInvalid = false;
    }

    /// <summary>
    /// [Command] Moves the cable head and paints it red while it hovers a consumer it could not legally feed —
    /// enforcing DAG acyclicity and Video-vs-Signal domain separation before drop.
    /// </summary>
    public void DragCable(double x, double y, NodeViewModel? hover, ControlPortPin? hoverControlPin = null)
    {
        EdgeViewModel? pending = PendingEdge;
        if (pending is null)
            return;

        PendingEdge = new EdgeViewModel(pending.X1, pending.Y1, x, y,
            fromId: pending.FromId, isControl: pending.IsControl,
            fromPortId: pending.FromPortId, signalKind: pending.SignalKind);

        if (!pending.IsControl)
        {
            NodeViewModel? videoTarget = hover;
            int snappedPort = -1;
            if (videoTarget is null)
                videoTarget = FindNearestVideoDropTarget(x, y, pending.FromId, out snappedPort);

            if (videoTarget is null)
            {
                PendingEdgeInvalid = false;
                return;
            }

            if (hover is null && snappedPort >= 0)
            {
                if (videoTarget.ControlInputs.Count > 0
                    && CanExtractAudioFromVideoOutput(pending.FromId, videoTarget))
                {
                    double pinY = videoTarget.Y + videoTarget.ControlInputs[0].CenterY;
                    PendingEdge = new EdgeViewModel(pending.X1, pending.Y1, videoTarget.X, pinY,
                        fromId: pending.FromId, isControl: false);
                }
                else
                {
                    double portX = videoTarget.GetVideoInputCenterX(snappedPort);
                    PendingEdge = new EdgeViewModel(pending.X1, pending.Y1, portX, videoTarget.Y,
                        fromId: pending.FromId, isControl: false);
                }
            }

            PendingEdgeInvalid = !CanExtractAudioFromVideoOutput(pending.FromId, videoTarget)
                && (videoTarget.IsControlNode
                    || videoTarget.Kind == NodeKind.Source
                    || (videoTarget.IsReroute && videoTarget.RerouteDomain is not (null or PortKind.Video))
                    || SceneEdit.WouldCycle(_graph, pending.FromId, videoTarget.InstanceId));
            return;
        }

        NodeViewModel? target = hover;
        ControlPortPin? targetPin = hoverControlPin;
        if (targetPin is null)
        {
            NodeViewModel? snapped = FindNearestControlDropTarget(x, y, pending.SignalKind, pending.FromId, out ControlPortPin? snappedPin);
            if (snapped is not null && (target is null || ReferenceEquals(target, snapped)))
            {
                target = snapped;
                targetPin = snappedPin;
            }
        }

        if (target is null)
        {
            PendingEdgeInvalid = false;
            return;
        }

        bool valid = CanControlConnect(pending, target, targetPin);
        if (valid && targetPin is not null)
        {
            PendingEdge = new EdgeViewModel(pending.X1, pending.Y1, target.X, target.Y + targetPin.CenterY,
                fromId: pending.FromId, isControl: true, fromPortId: pending.FromPortId, signalKind: pending.SignalKind);
        }

        PendingEdgeInvalid = !valid;
    }

    /// <summary>
    /// [Query] Finds the closest compatible control input pin within <paramref name="maxRadius"/> scene pixels
    /// for magnetic grab/drop snapping.
    /// </summary>
    public NodeViewModel? FindNearestControlDropTarget(
        double sceneX,
        double sceneY,
        PortKind signalKind,
        string fromInstanceId,
        out ControlPortPin? bestPin,
        double maxRadius = 22.0)
    {
        bestPin = null;
        NodeViewModel? bestNode = null;
        double bestDistSq = maxRadius * maxRadius;

        for (int i = 0; i < Nodes.Count; i++)
        {
            NodeViewModel candidate = Nodes[i];
            if (candidate.Kind == NodeKind.Source || (candidate.Kind == NodeKind.Output && signalKind != PortKind.Spectrum))
                continue;
            if (string.Equals(candidate.InstanceId, fromInstanceId, StringComparison.Ordinal))
                continue;
            if (SceneEdit.WouldControlCycle(_graph, fromInstanceId, candidate.InstanceId))
                continue;

            for (int p = 0; p < candidate.ControlInputs.Count; p++)
            {
                ControlPortPin pin = candidate.ControlInputs[p];
                bool compatible = candidate.IsReroute
                    ? candidate.RerouteDomain is null
                    : pin.IsExposedParam
                        ? signalKind != PortKind.Spectrum
                        : string.Equals(pin.PortId, "__param__", StringComparison.Ordinal)
                            ? signalKind != PortKind.Spectrum && BuildControlTargetCandidates(candidate, signalKind).Count > 0
                            : ControlNodeCatalog.ArePortsCompatible(signalKind, pin.Kind);
                if (!compatible)
                    continue;

                double dx = sceneX - candidate.X;
                double dy = sceneY - (candidate.Y + pin.CenterY);
                double distSq = dx * dx + dy * dy;
                if (distSq <= bestDistSq)
                {
                    bestDistSq = distSq;
                    bestNode = candidate;
                    bestPin = pin;
                }
            }
        }

        return bestNode;
    }

    /// <summary>
    /// [Query] Finds the closest compatible video input port within <paramref name="maxRadius"/> scene pixels.
    /// </summary>
    public NodeViewModel? FindNearestVideoDropTarget(
        double sceneX,
        double sceneY,
        string fromInstanceId,
        out int bestPort,
        double maxRadius = 22.0)
    {
        bestPort = -1;
        NodeViewModel? bestNode = null;
        double bestDistSq = maxRadius * maxRadius;

        for (int i = 0; i < Nodes.Count; i++)
        {
            NodeViewModel candidate = Nodes[i];
            if (CanExtractAudioFromVideoOutput(fromInstanceId, candidate)
                && candidate.ControlInputs.Count > 0)
            {
                double dxPin = sceneX - candidate.X;
                double dyPin = sceneY - (candidate.Y + candidate.ControlInputs[0].CenterY);
                double pinDistSq = dxPin * dxPin + dyPin * dyPin;
                if (pinDistSq <= bestDistSq)
                {
                    bestDistSq = pinDistSq;
                    bestNode = candidate;
                    bestPort = 0;
                }
                continue;
            }

            if (candidate.IsControlNode || candidate.Kind == NodeKind.Source
                || (candidate.IsReroute && candidate.RerouteDomain is not (null or PortKind.Video)))
                continue;
            if (string.Equals(candidate.InstanceId, fromInstanceId, StringComparison.Ordinal))
                continue;
            if (SceneEdit.WouldCycle(_graph, fromInstanceId, candidate.InstanceId))
                continue;

            int portCount = candidate.VideoInputPortCount;
            for (int p = 0; p < portCount; p++)
            {
                double px = candidate.GetVideoInputCenterX(p);
                double dx = sceneX - px;
                double dy = sceneY - candidate.Y;
                double distSq = dx * dx + dy * dy;
                if (distSq <= bestDistSq)
                {
                    bestDistSq = distSq;
                    bestNode = candidate;
                    bestPort = p;
                }
            }
        }

        return bestNode;
    }

    /// <summary>
    /// [Command] Wires a video cable into a consumer port. A rejected connection leaves the scene untouched.
    /// </summary>
    public bool CompleteCable(NodeViewModel to, int port)
    {
        ArgumentNullException.ThrowIfNull(to);

        EdgeViewModel? pending = PendingEdge;
        PendingEdge = null;
        PendingEdgeInvalid = false;
        if (pending is null || pending.IsControl)
            return false;

        if (CanExtractAudioFromVideoOutput(pending.FromId, to))
            return CommitControlEdge(ControlEdge.ForPort(pending.FromId, "spectrum", to.InstanceId, "spectrum"));

        SceneGraph updated;
        try
        {
            updated = SceneEdit.Connect(_graph, pending.FromId, to.InstanceId, port);
        }
        catch (SceneValidationException)
        {
            return false;
        }

        if (ReferenceEquals(updated, _graph))
            return false;

        Load(PinMissingPositions(updated));
        SceneChanged?.Invoke(updated);
        return true;
    }

    /// <summary>
    /// [Command] Attempts to complete a dragged control cable onto <paramref name="to"/>. Returns true when wired
    /// directly (onto an explicit control input port or Spectrum auto-port), or populates <paramref name="candidates"/>
    /// so the UI can show a compact target-parameter picker menu.
    /// </summary>
    public bool TryCompleteControlCable(
        NodeViewModel to,
        ControlPortPin? explicitControlPin,
        out EdgeViewModel? capturedPending,
        out IReadOnlyList<ControlTargetCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(to);

        EdgeViewModel? pending = PendingEdge;
        PendingEdge = null;
        PendingEdgeInvalid = false;
        capturedPending = pending;
        candidates = Array.Empty<ControlTargetCandidate>();
        if (pending is null || !pending.IsControl)
            return false;

        if (!CanControlConnect(pending, to, explicitControlPin))
            return false;

        if (to.IsReroute)
            return CommitControlEdge(ControlEdge.ForPort(
                pending.FromId, pending.FromPortId, to.InstanceId, SceneGraph.RerouteInputPortId));

        if (explicitControlPin is { IsExposedParam: true })
        {
            IReadOnlyList<ControlTargetCandidate> matching = BuildControlTargetCandidates(to, pending.SignalKind)
                .Where(c => !c.IsSignalPort && string.Equals(c.TargetId, explicitControlPin.PortId, StringComparison.Ordinal))
                .ToArray();
            if (matching.Count <= 1)
            {
                int comp = matching.Count == 1 ? matching[0].Component : 0;
                return CommitControlEdge(ControlEdge.ForParam(
                    pending.FromId, pending.FromPortId, to.InstanceId, explicitControlPin.PortId, comp));
            }

            candidates = matching;
            return false;
        }

        if (explicitControlPin is not null && !string.Equals(explicitControlPin.PortId, "__param__", StringComparison.Ordinal))
            return CommitControlEdge(ControlEdge.ForPort(
                pending.FromId, pending.FromPortId, to.InstanceId, explicitControlPin.PortId));

        if (pending.SignalKind == PortKind.Spectrum
            && (to.EffectId is ControlNodeCatalog.AudioReactId or ControlNodeCatalog.AudioExtractId
                or ControlNodeCatalog.BeatReactId
                || to.Kind == NodeKind.Output))
        {
            return CommitControlEdge(ControlEdge.ForPort(
                pending.FromId, pending.FromPortId, to.InstanceId, "spectrum"));
        }

        candidates = BuildControlTargetCandidates(to, pending.SignalKind);
        return false;
    }

    /// <summary>[Command] Finishes a control cable drop after the user selects a target parameter/port from the picker.</summary>
    public bool CompleteControlCableToTarget(EdgeViewModel pending, NodeViewModel to, ControlTargetCandidate choice)
    {
        ArgumentNullException.ThrowIfNull(pending);
        ArgumentNullException.ThrowIfNull(to);
        ArgumentNullException.ThrowIfNull(choice);

        PendingEdge = null;
        PendingEdgeInvalid = false;

        ControlEdge edge = choice.IsSignalPort
            ? ControlEdge.ForPort(pending.FromId, pending.FromPortId, to.InstanceId, choice.TargetId)
            : ControlEdge.ForParam(pending.FromId, pending.FromPortId, to.InstanceId, choice.TargetId,
                choice.Component);

        return CommitControlEdge(edge);
    }

    /// <summary>
    /// [Command] Creates a new node from <paramref name="entry"/> at the drop coordinates and wires the active
    /// <see cref="PendingEdge"/> into its compatible input. Returns true when fully wired; returns false with
    /// populated <paramref name="candidates"/> when an Effect/Merge node has multiple modulatable parameters
    /// requiring the caller to open the parameter picker.
    /// </summary>
    public bool TryCreateAndConnectFromPendingCable(
        NodePaletteEntry entry,
        double sceneX,
        double sceneY,
        out NodeViewModel? createdNode,
        out EdgeViewModel? capturedPending,
        out IReadOnlyList<ControlTargetCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(entry);

        createdNode = null;
        candidates = Array.Empty<ControlTargetCandidate>();
        EdgeViewModel? pending = PendingEdge;
        capturedPending = pending;
        if (pending is null)
            return false;

        if (!TryResolveEntrySpec(entry, out NodeKind kind, out string effectId,
                out IReadOnlyDictionary<string, ParamValue> parameters, out IEffect? catalogEffect))
        {
            CancelCable();
            return false;
        }

        SceneGraph baseGraph = PinMissingPositions(_graph);
        string newId = NextInstanceId();
        int videoPorts = catalogEffect?.InputPorts.Count ?? (kind == NodeKind.Merge ? 4 : 1);
        CanvasPosition pos = ComputeDropPosition(kind, pending.IsControl, sceneX, sceneY, videoPorts);
        SceneNode added = new(newId, kind, effectId, Enabled: true, parameters, pos);

        if (!pending.IsControl)
        {
            if (kind is not (NodeKind.Effect or NodeKind.Merge or NodeKind.Output or NodeKind.Reroute)
                || (catalogEffect is not null && catalogEffect.Category == EffectCategory.Generator))
            {
                CancelCable();
                return false;
            }

            SceneGraph updated;
            try
            {
                SceneGraph withNode = SceneEdit.AppendNode(baseGraph, added);
                updated = SceneEdit.Connect(withNode, pending.FromId, newId, 0);
            }
            catch (SceneValidationException)
            {
                CancelCable();
                return false;
            }

            PendingEdge = null;
            PendingEdgeInvalid = false;
            Load(updated);
            SceneChanged?.Invoke(updated);
            createdNode = FindNodeView(newId);
            return true;
        }

        // Control cable drop onto Reroute, Output (Spectrum only), or a Control node: wire directly.
        if (kind == NodeKind.Reroute || kind == NodeKind.Output || kind.IsControl())
        {
            string? targetPortId = kind == NodeKind.Reroute
                ? SceneGraph.RerouteInputPortId
                : ResolveCompatibleControlPortId(kind, effectId, pending.SignalKind);
            if (targetPortId is null)
            {
                CancelCable();
                return false;
            }

            ControlEdge controlEdge = ControlEdge.ForPort(pending.FromId, pending.FromPortId, newId, targetPortId);
            SceneGraph updated;
            try
            {
                SceneGraph withNode = SceneEdit.AppendNode(baseGraph, added);
                updated = SceneEdit.ConnectControl(withNode, controlEdge);
            }
            catch (SceneValidationException)
            {
                CancelCable();
                return false;
            }

            PendingEdge = null;
            PendingEdgeInvalid = false;
            Load(updated);
            SceneChanged?.Invoke(updated);
            createdNode = FindNodeView(newId);
            return true;
        }

        // Control cable drop onto Effect or Merge: Spectrum cannot modulate parameters.
        if (pending.SignalKind == PortKind.Spectrum || kind is not (NodeKind.Effect or NodeKind.Merge))
        {
            CancelCable();
            return false;
        }

        SceneGraph appended;
        try
        {
            appended = SceneEdit.AppendNode(baseGraph, added);
        }
        catch (SceneValidationException)
        {
            CancelCable();
            return false;
        }

        // Probe candidates on the appended graph before deciding whether to auto-wire a single param or prompt.
        Load(appended);
        createdNode = FindNodeView(newId);
        if (createdNode is null)
        {
            CancelCable();
            return false;
        }

        candidates = BuildControlTargetCandidates(createdNode, pending.SignalKind);
        if (candidates.Count == 0)
        {
            // Roll back the unmodulatable node so no orphan card is left behind.
            Load(baseGraph);
            createdNode = null;
            CancelCable();
            return false;
        }

        if (candidates.Count == 1)
        {
            ControlTargetCandidate only = candidates[0];
            ControlEdge singleEdge = ControlEdge.ForParam(
                pending.FromId, pending.FromPortId, newId, only.TargetId, only.Component);
            try
            {
                SceneGraph wired = SceneEdit.ConnectControl(appended, singleEdge);
                PendingEdge = null;
                PendingEdgeInvalid = false;
                Load(wired);
                SceneChanged?.Invoke(wired);
                createdNode = FindNodeView(newId);
                candidates = Array.Empty<ControlTargetCandidate>();
                return true;
            }
            catch (SceneValidationException)
            {
                Load(baseGraph);
                createdNode = null;
                candidates = Array.Empty<ControlTargetCandidate>();
                CancelCable();
                return false;
            }
        }

        // Multiple modulatable parameters: commit the node, keep PendingEdge aimed at its left pin until
        // the caller's parameter picker commits or cancels.
        PendingEdge = new EdgeViewModel(
            pending.X1, pending.Y1, createdNode.X, createdNode.Y + createdNode.Height / 2d,
            fromId: pending.FromId, isControl: true, fromPortId: pending.FromPortId, signalKind: pending.SignalKind);
        PendingEdgeInvalid = false;
        SceneChanged?.Invoke(appended);
        return false;
    }

    private bool TryResolveEntrySpec(
        NodePaletteEntry entry,
        out NodeKind kind,
        out string effectId,
        out IReadOnlyDictionary<string, ParamValue> parameters,
        out IEffect? catalogEffect)
    {
        catalogEffect = null;
        switch (entry.Kind)
        {
            case NodePaletteKind.Merge:
                kind = NodeKind.Merge;
                effectId = "core.merge";
                parameters = DefaultMergeParams();
                return true;

            case NodePaletteKind.Output:
                kind = NodeKind.Output;
                effectId = OutputNodeCatalog.EffectId;
                parameters = SceneNode.EmptyParams;
                return true;

            case NodePaletteKind.Reroute:
                kind = NodeKind.Reroute;
                effectId = SceneGraph.RerouteEffectId;
                parameters = SceneNode.EmptyParams;
                return true;

            case NodePaletteKind.Control when ControlNodeCatalog.TryGet(entry.Id, out ControlNodeDescriptor? desc):
                kind = desc.Kind;
                effectId = desc.Id;
                parameters = ControlNodeCatalog.DefaultParamsFor(desc.Id);
                return true;

            case NodePaletteKind.Effect when Find(entry.Id) is { } effect:
                kind = NodeKind.Effect;
                effectId = effect.Id;
                parameters = SceneNode.EmptyParams;
                catalogEffect = effect;
                return true;

            default:
                kind = default;
                effectId = string.Empty;
                parameters = SceneNode.EmptyParams;
                return false;
        }
    }

    private static CanvasPosition ComputeDropPosition(NodeKind kind, bool isControlCable, double sceneX, double sceneY,
        int videoPortCount = 1)
    {
        if (!double.IsFinite(sceneX) || !double.IsFinite(sceneY))
            return new CanvasPosition((float)Padding, (float)Padding);

        if (kind == NodeKind.Reroute)
        {
            return isControlCable
                ? new CanvasPosition((float)sceneX, (float)(sceneY - RerouteSize / 2d))
                : new CanvasPosition((float)(sceneX - RerouteSize / 2d), (float)sceneY);
        }

        if (isControlCable)
        {
            // Align the card's left-edge control input pin vertically with the drop point.
            return new CanvasPosition((float)sceneX, (float)(sceneY - NodeHeight / 2d));
        }

        // Align the top video input pin (port 0) with the drop point so the cable lands straight down.
        double portOffsetX = kind == NodeKind.Merge
            ? NodeWidth / 5.0
            : videoPortCount >= 2 ? NodeWidth / (videoPortCount + 1.0) : NodeWidth / 2.0;
        return new CanvasPosition((float)(sceneX - portOffsetX), (float)sceneY);
    }

    private static string? ResolveCompatibleControlPortId(NodeKind kind, string effectId, PortKind signalKind)
    {
        if (kind == NodeKind.Output)
            return signalKind == PortKind.Spectrum ? "spectrum" : null;

        if (!ControlNodeCatalog.TryGet(effectId, out ControlNodeDescriptor? desc))
            return null;

        // Prefer an exact PortKind match (e.g. Trigger -> reset, Scalar -> rateMod) before falling back to Scalar<->Trigger bus compatibility.
        for (int i = 0; i < desc.Inputs.Count; i++)
        {
            if (desc.Inputs[i].Kind == signalKind)
                return desc.Inputs[i].Id;
        }

        for (int i = 0; i < desc.Inputs.Count; i++)
        {
            if (ControlNodeCatalog.ArePortsCompatible(signalKind, desc.Inputs[i].Kind))
                return desc.Inputs[i].Id;
        }

        return null;
    }

    private bool CanControlConnect(EdgeViewModel pending, NodeViewModel hover, ControlPortPin? hoverPin)
    {
        if (hover.Kind == NodeKind.Source || (hover.Kind == NodeKind.Output && pending.SignalKind != PortKind.Spectrum))
            return false;
        if (SceneEdit.WouldControlCycle(_graph, pending.FromId, hover.InstanceId))
            return false;
        if (hover.IsReroute)
            return hover.RerouteDomain is null;

        if (hoverPin is { IsExposedParam: true })
            return pending.SignalKind != PortKind.Spectrum;

        if (hoverPin is not null && !string.Equals(hoverPin.PortId, "__param__", StringComparison.Ordinal))
            return ControlNodeCatalog.ArePortsCompatible(pending.SignalKind, hoverPin.Kind);

        if (pending.SignalKind == PortKind.Spectrum)
        {
            if (hover.Kind == NodeKind.Output)
                return true;

            return hover.IsControlNode
                && ControlNodeCatalog.TryGet(hover.EffectId, out ControlNodeDescriptor? desc)
                && desc.FindInput("spectrum") is not null;
        }

        return BuildControlTargetCandidates(hover, pending.SignalKind).Count > 0;
    }

    private IReadOnlyList<ControlTargetCandidate> BuildControlTargetCandidates(NodeViewModel target, PortKind signalKind)
    {
        if (signalKind == PortKind.Spectrum)
            return Array.Empty<ControlTargetCandidate>();

        List<ControlTargetCandidate> result = new();
        IReadOnlyList<EffectParam>? declared = Find(target.EffectId)?.Params;

        if (target.IsControlNode && ControlNodeCatalog.TryGet(target.EffectId, out ControlNodeDescriptor? ctrlDesc))
        {
            for (int i = 0; i < ctrlDesc.Inputs.Count; i++)
            {
                ControlPortDescriptor port = ctrlDesc.Inputs[i];
                if (ControlNodeCatalog.ArePortsCompatible(signalKind, port.Kind))
                    result.Add(new ControlTargetCandidate(port.Id, 0, $"Вход: {port.Title}", IsSignalPort: true));
            }
            declared = ctrlDesc.Params;
        }

        if (declared is not null)
        {
            for (int i = 0; i < declared.Count; i++)
            {
                EffectParam p = declared[i];
                int width = ParamValue.SlotCountOf(p.Type);
                if (width <= 0 || p.AutoDriven)
                    continue;
                if (width == 1)
                {
                    result.Add(new ControlTargetCandidate(
                        p.Id, 0, FormatTargetLabel(target.InstanceId, p.Id, 0, p.Title), IsSignalPort: false));
                }
                else
                {
                    string[] labels = p.Type == ParamType.Color ? ["R", "G", "B", "A"] : ["X", "Y", "Z", "W"];
                    for (int c = 0; c < width; c++)
                    {
                        string baseLabel = $"{p.Title} · {labels[c]}";
                        result.Add(new ControlTargetCandidate(
                            p.Id, c, FormatTargetLabel(target.InstanceId, p.Id, c, baseLabel), IsSignalPort: false));
                    }
                }
            }
        }

        return result;
    }

    private string FormatTargetLabel(string targetNodeId, string targetId, int component, string baseLabel)
    {
        int count = 0;
        for (int i = 0; i < _graph.ControlEdges.Count; i++)
        {
            ControlEdge edge = _graph.ControlEdges[i];
            if (string.Equals(edge.ToInstanceId, targetNodeId, StringComparison.Ordinal)
                && string.Equals(edge.ToTargetId, targetId, StringComparison.Ordinal)
                && edge.TargetComponent == component)
            {
                count++;
            }
        }

        return count > 0 ? $"{baseLabel} (● {count})" : baseLabel;
    }

    private bool CommitControlEdge(ControlEdge edge)
    {
        SceneGraph updated;
        try
        {
            updated = SceneEdit.ConnectControl(PinMissingPositions(_graph), edge);
        }
        catch (SceneValidationException)
        {
            return false;
        }

        if (ReferenceEquals(updated, _graph))
            return false;

        Load(updated);
        SceneChanged?.Invoke(updated);
        return true;
    }

    private void UpdateControlEdge(ControlEdge updatedEdge)
    {
        SceneGraph updated;
        try
        {
            updated = SceneEdit.ConnectControl(_graph, updatedEdge);
        }
        catch (SceneValidationException)
        {
            return;
        }

        if (ReferenceEquals(updated, _graph))
            return;

        _graph = updated;
        Edges = BuildEdges(_graph);
        OnPropertyChanged(nameof(Edges));
        SceneChanged?.Invoke(updated);
    }

    private void DeleteControlEdge(ControlEdge edge)
    {
        SceneGraph updated = SceneEdit.DisconnectControl(
            _graph, edge.FromInstanceId, edge.FromPortId, edge.ToInstanceId, edge.ToTargetId, edge.TargetComponent);
        if (ReferenceEquals(updated, _graph))
            return;

        Load(PinMissingPositions(updated));
        SceneChanged?.Invoke(updated);
    }

    private string ResolveNodeTitle(string instanceId)
        => FindNodeView(instanceId)?.Title ?? instanceId;

    /// <summary>[Command] Drops the cable in flight without wiring anything.</summary>
    public void CancelCable()
    {
        PendingEdge = null;
        PendingEdgeInvalid = false;
    }

    /// <summary>[Command] Cuts the selected node (and its cables) or cuts the selected cable.</summary>
    public bool DeleteSelected()
    {
        if (Selected is null)
            return SelectedEdge is not null && DisconnectEdge(SelectedEdge);

        SceneGraph updated;
        try
        {
            updated = SceneEdit.RemoveRerouteReconnecting(_graph, Selected.InstanceId);
        }
        catch (SceneValidationException)
        {
            return false;
        }

        if (ReferenceEquals(updated, _graph))
            return false;

        Select(null);
        Load(PinMissingPositions(updated));
        SceneChanged?.Invoke(updated);
        return true;
    }

    /// <summary>
    /// [Command] The palette drop-on-a-cable gesture (spec §11.2): the effect is inserted into the cable nearest the
    /// drop point, which is how a chain is built without dragging both ends. False when no cable is close enough.
    /// </summary>
    public bool DropEffectOnEdge(IEffect effect, double x, double y)
    {
        ArgumentNullException.ThrowIfNull(effect);

        EdgeViewModel? nearest = null;
        double best = PaletteSnapDistance;
        IReadOnlyList<EdgeViewModel> edges = Edges;
        for (int i = 0; i < edges.Count; i++)
        {
            if (edges[i].IsControl)
                continue;
            double distance = edges[i].DistanceTo(x, y);
            if (distance >= best)
                continue;
            best = distance;
            nearest = edges[i];
        }

        if (nearest is null || nearest.FromId.Length == 0)
            return false;

        CanvasPosition pos = new((float)(x - NodeWidth / 2d), (float)(y - NodeHeight / 2d));
        SceneNode node = new(NextInstanceId(), NodeKind.Effect, effect.Id, Enabled: true, SceneNode.EmptyParams, pos);
        SceneGraph updated;
        try
        {
            updated = SceneEdit.InsertOnEdge(_graph, nearest.FromId, nearest.ToId, nearest.ToPort, node);
        }
        catch (SceneValidationException)
        {
            return false;
        }

        Load(PinMissingPositions(updated));
        SceneChanged?.Invoke(_graph);
        return true;
    }

    /// <summary>
    /// [Command] Drop a palette effect: splice a video cable unless a card covers the point; otherwise append
    /// a disconnected node at the drop point.
    /// </summary>
    public SceneGraph DropPaletteEffect(IEffect effect, double x, double y, bool overCard)
    {
        ArgumentNullException.ThrowIfNull(effect);
        if (!overCard && NodeAt(x, y) is null && DropEffectOnEdge(effect, x, y))
            return _graph;

        return AddEffectStandalone(effect, x, y);
    }

    /// <summary>
    /// [Query] Lowest input port a new cable can land on: a merge fills its four ports in order, every other node
    /// takes port 0 (its only one). -1 when the node is already fully wired.
    /// </summary>
    public int NextFreePort(NodeViewModel to)
    {
        ArgumentNullException.ThrowIfNull(to);

        if (PendingEdge is { IsControl: false } pending && CanExtractAudioFromVideoOutput(pending.FromId, to))
            return 0;

        int ports = to.VideoInputPortCount;
        bool[] taken = new bool[ports];
        IReadOnlyList<SceneEdge> edges = _graph.Edges;
        for (int i = 0; i < edges.Count; i++)
        {
            SceneEdge edge = edges[i];
            if (!string.Equals(edge.ToInstanceId, to.InstanceId, StringComparison.Ordinal))
                continue;
            if ((uint)edge.ToPort < (uint)ports)
                taken[edge.ToPort] = true;
        }

        for (int port = 0; port < ports; port++)
        {
            if (!taken[port])
                return port;
        }

        return -1;
    }

    /// <summary>[Query] True when dragging a video output dot from a video/camera node onto <c>ctrl.audio_extract</c> can create an audio-spectrum link.</summary>
    private bool CanExtractAudioFromVideoOutput(string fromId, NodeViewModel to)
    {
        if (!string.Equals(to.EffectId, ControlNodeCatalog.AudioExtractId, StringComparison.Ordinal))
            return false;
        if (string.Equals(fromId, to.InstanceId, StringComparison.Ordinal))
            return false;

        SceneNode? fromNode = null;
        for (int i = 0; i < _graph.Nodes.Count; i++)
        {
            if (string.Equals(_graph.Nodes[i].InstanceId, fromId, StringComparison.Ordinal))
            {
                fromNode = _graph.Nodes[i];
                break;
            }
        }

        return fromNode is not null
            && ControlNodeCatalog.IsVideoAudioProducer(fromNode)
            && !SceneEdit.WouldControlCycle(_graph, fromId, to.InstanceId);
    }

    /// <summary>[Query] Catalog effect by id, for a palette drag that arrives as a string payload.</summary>
    public IEffect? EffectById(string effectId) => Find(effectId);

    private SceneGraph PinMissingPositions(SceneGraph graph)
    {
        if (Nodes.Count == 0 || graph.Nodes.Count == 0)
            return graph;

        bool changed = false;
        SceneNode[] updated = new SceneNode[graph.Nodes.Count];
        for (int i = 0; i < updated.Length; i++)
        {
            SceneNode node = graph.Nodes[i];
            if (node.Position is not null)
            {
                updated[i] = node;
                continue;
            }

            NodeViewModel? existing = null;
            for (int n = 0; n < Nodes.Count; n++)
            {
                if (string.Equals(Nodes[n].InstanceId, node.InstanceId, StringComparison.Ordinal))
                {
                    existing = Nodes[n];
                    break;
                }
            }

            if (existing is not null)
            {
                updated[i] = node with { Position = new CanvasPosition((float)existing.X, (float)existing.Y) };
                changed = true;
            }
            else
            {
                updated[i] = node;
            }
        }

        return changed ? SceneGraph.Create(updated, graph.Edges, graph.ControlEdges) : graph;
    }

    /// <summary>[Command] Mirrors a UI parameter change into the local graph and node card without triggering a full scene reload.</summary>
    private void SyncNodeParam(string instanceId, string paramId, ParamValue value)
    {
        for (int i = 0; i < _graph.Nodes.Count; i++)
        {
            SceneNode current = _graph.Nodes[i];
            if (!string.Equals(current.InstanceId, instanceId, StringComparison.Ordinal))
                continue;

            Dictionary<string, ParamValue> updatedParams = new(current.Params.Count + 1, StringComparer.Ordinal);
            foreach (KeyValuePair<string, ParamValue> pair in current.Params)
                updatedParams[pair.Key] = pair.Value;
            updatedParams[paramId] = value;

            SceneNode[] nodes = new SceneNode[_graph.Nodes.Count];
            for (int n = 0; n < nodes.Length; n++)
                nodes[n] = n == i ? current with { Params = updatedParams } : _graph.Nodes[n];

            _graph = SceneGraph.Create(nodes, _graph.Edges, _graph.ControlEdges);
            for (int v = 0; v < Nodes.Count; v++)
            {
                if (string.Equals(Nodes[v].InstanceId, instanceId, StringComparison.Ordinal))
                {
                    Nodes[v].UpdateParams(updatedParams);
                    break;
                }
            }
            GraphEditCommitted?.Invoke(_graph, $"param:{instanceId}:{paramId}", "Параметр");
            return;
        }
    }

    /// <summary>[Command] Persists a <see cref="GradientValue"/> edit and pushes it live to the render scheduler.</summary>
    public void SyncNodeGradient(string instanceId, string paramId, GradientValue gradient)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        ArgumentException.ThrowIfNullOrEmpty(paramId);
        ArgumentNullException.ThrowIfNull(gradient);

        for (int i = 0; i < _graph.Nodes.Count; i++)
        {
            SceneNode current = _graph.Nodes[i];
            if (!string.Equals(current.InstanceId, instanceId, StringComparison.Ordinal))
                continue;

            Dictionary<string, GradientValue> updatedGradients = current.Gradients is null
                ? new Dictionary<string, GradientValue>(1, StringComparer.Ordinal)
                : new Dictionary<string, GradientValue>(current.Gradients, StringComparer.Ordinal);
            updatedGradients[paramId] = gradient;

            SceneNode[] nodes = new SceneNode[_graph.Nodes.Count];
            for (int n = 0; n < nodes.Length; n++)
                nodes[n] = n == i ? current with { Gradients = updatedGradients } : _graph.Nodes[n];

            _graph = SceneGraph.Create(nodes, _graph.Edges, _graph.ControlEdges);
            for (int v = 0; v < Nodes.Count; v++)
            {
                if (string.Equals(Nodes[v].InstanceId, instanceId, StringComparison.Ordinal))
                {
                    Nodes[v].UpdateGradients(updatedGradients);
                    break;
                }
            }
            SceneChanged?.Invoke(_graph);
            return;
        }
    }

    /// <summary>[Command] Persists a custom function body edit and pushes it live to the running scene graph.</summary>
    public void SyncNodeCustom(string instanceId, CustomNodeData custom)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        ArgumentNullException.ThrowIfNull(custom);

        for (int i = 0; i < _graph.Nodes.Count; i++)
        {
            SceneNode current = _graph.Nodes[i];
            if (!string.Equals(current.InstanceId, instanceId, StringComparison.Ordinal))
                continue;

            SceneNode[] nodes = new SceneNode[_graph.Nodes.Count];
            for (int n = 0; n < nodes.Length; n++)
                nodes[n] = n == i ? current with { Custom = custom } : _graph.Nodes[n];

            _graph = SceneGraph.Create(nodes, _graph.Edges, _graph.ControlEdges);
            for (int v = 0; v < Nodes.Count; v++)
            {
                if (string.Equals(Nodes[v].InstanceId, instanceId, StringComparison.Ordinal))
                {
                    Nodes[v].UpdateCustom(custom);
                    break;
                }
            }
            SceneChanged?.Invoke(_graph);
            return;
        }
    }

    /// <summary>[Command] Mirrors a UI bypass toggle into the local graph so subsequent moves or structural edits keep it.</summary>
    private void SyncNodeBypass(string instanceId, bool enabled)
    {
        for (int i = 0; i < _graph.Nodes.Count; i++)
        {
            SceneNode current = _graph.Nodes[i];
            if (!string.Equals(current.InstanceId, instanceId, StringComparison.Ordinal))
                continue;
            if (current.Enabled == enabled)
                return;

            SceneNode[] nodes = new SceneNode[_graph.Nodes.Count];
            for (int n = 0; n < nodes.Length; n++)
                nodes[n] = n == i ? current with { Enabled = enabled } : _graph.Nodes[n];

            _graph = SceneGraph.Create(nodes, _graph.Edges, _graph.ControlEdges);
            GraphEditCommitted?.Invoke(_graph, null, "Bypass");
            return;
        }
    }

    private static IReadOnlyList<ExposedParamPinSpec> BuildExposedPinSpecs(
        SceneNode node, IEffect? effect, IReadOnlyList<ControlEdge> controlEdges)
    {
        if (node.Kind is not (NodeKind.Effect or NodeKind.Merge))
            return Array.Empty<ExposedParamPinSpec>();

        List<string> orderedIds = new();
        HashSet<string> seen = new(StringComparer.Ordinal);
        if (node.ExposedParams is { Count: > 0 } pinned)
        {
            for (int i = 0; i < pinned.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(pinned[i]) && seen.Add(pinned[i]))
                    orderedIds.Add(pinned[i]);
            }
        }

        for (int i = 0; i < controlEdges.Count; i++)
        {
            ControlEdge edge = controlEdges[i];
            if (string.Equals(edge.ToInstanceId, node.InstanceId, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(edge.ToTargetId)
                && seen.Add(edge.ToTargetId))
            {
                orderedIds.Add(edge.ToTargetId);
            }
        }

        if (orderedIds.Count == 0)
            return Array.Empty<ExposedParamPinSpec>();

        ExposedParamPinSpec[] specs = new ExposedParamPinSpec[orderedIds.Count];
        for (int i = 0; i < orderedIds.Count; i++)
        {
            string id = orderedIds[i];
            string label = id;
            if (effect is not null)
            {
                for (int p = 0; p < effect.Params.Count; p++)
                {
                    if (string.Equals(effect.Params[p].Id, id, StringComparison.Ordinal))
                    {
                        label = effect.Params[p].Title;
                        break;
                    }
                }
            }
            specs[i] = new ExposedParamPinSpec(id, label);
        }

        return specs;
    }

    private string? TitleOf(string effectId) => Find(effectId)?.Title;

    private string? DescriptionOf(string effectId) => Find(effectId)?.Description;

    private IEffect? Find(string effectId)
    {
        for (int i = 0; i < _catalog.Count; i++)
        {
            if (string.Equals(_catalog[i].Id, effectId, StringComparison.Ordinal))
                return _catalog[i];
        }

        return null;
    }

    private string NextInstanceId()
    {
        while (true)
        {
            string candidate = "n_add_" + (++_addedNodes).ToString(CultureInfo.InvariantCulture);
            bool taken = false;
            for (int i = 0; i < _graph.Nodes.Count; i++)
            {
                if (!string.Equals(_graph.Nodes[i].InstanceId, candidate, StringComparison.Ordinal))
                    continue;
                taken = true;
                break;
            }

            if (!taken)
                return candidate;
        }
    }
}
