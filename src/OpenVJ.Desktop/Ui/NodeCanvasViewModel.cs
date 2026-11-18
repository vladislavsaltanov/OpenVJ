using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using OpenVJ.Control.Commands;
using OpenVJ.Control.Modulation;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// The DAG panel: lays a scene out by topological rank (sources on the top row, each rank one row below), draws the
/// cables and opens the parameter popover for a node. The graph it holds is the model the engine renders, so every
/// structural edit is raised as <see cref="SceneChanged"/> for the shell to hand to the render loop.
/// </summary>
public sealed class NodeCanvasViewModel : ObservableObject
{
    /// <summary>Card width; two of them plus <see cref="ColumnGap"/> fit the 330 px right column.</summary>
    public const double NodeWidth = 132;

    public const double NodeHeight = 46;

    public const double ColumnGap = 16;

    /// <summary>Vertical gap between ranks: room for the arrow head and the merge port label.</summary>
    public const double RowGap = 44;

    public const double Padding = 8;

    /// <summary>Narrowest canvas; wider ranks stretch it instead of clipping the cards.</summary>
    public const double MinimumWidth = 310;

    private readonly Action<FrameCommand> _send;
    private readonly Func<string, IReadOnlyList<Modulator>> _routesFor;
    private readonly Action<string, IReadOnlyList<Modulator>> _setRoutes;
    private readonly List<IEffect> _catalog = new();
    private SceneGraph _graph = SceneGraph.Empty;
    private NodeParamsViewModel? _params;
    private double _canvasWidth = MinimumWidth;
    private double _canvasHeight;
    private int _addedNodes;

    /// <param name="routesFor">Lookup the parameter popover seeds its LFO editors from; empty when omitted.</param>
    /// <param name="setRoutes">Sink the popover publishes a node's rebuilt route list to; a no-op when omitted.</param>
    public NodeCanvasViewModel(Action<FrameCommand> send,
        Func<string, IReadOnlyList<Modulator>>? routesFor = null,
        Action<string, IReadOnlyList<Modulator>>? setRoutes = null)
    {
        _send = send ?? throw new ArgumentNullException(nameof(send));
        _routesFor = routesFor ?? EmptyRoutes;
        _setRoutes = setRoutes ?? IgnoreRoutes;
        Nodes = new ObservableCollection<NodeViewModel>();
        Edges = Array.Empty<EdgeViewModel>();
        CloseParamsCommand = new RelayCommand(CloseParams);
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
            if (SetProperty(ref _params, value))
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

    /// <summary>Raised on every structural edit with the graph the engine must run next.</summary>
    public event Action<SceneGraph>? SceneChanged;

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
            return;
        }

        int[] ranks = ComputeRanks(graph);
        int rows = 0;
        for (int i = 0; i < ranks.Length; i++)
            rows = Math.Max(rows, ranks[i] + 1);

        int[] perRow = new int[rows];
        for (int i = 0; i < ranks.Length; i++)
            perRow[ranks[i]]++;

        double widest = 0;
        for (int row = 0; row < rows; row++)
            widest = Math.Max(widest, RowWidth(perRow[row]));

        double inner = Math.Max(MinimumWidth - 2 * Padding, widest);
        double width = inner + 2 * Padding;
        double height = 2 * Padding + rows * NodeHeight + (rows - 1) * RowGap;

        int[] placed = new int[rows];
        for (int i = 0; i < graph.Nodes.Count; i++)
        {
            SceneNode node = graph.Nodes[i];
            int rank = ranks[i];
            double rowWidth = RowWidth(perRow[rank]);
            double left = Padding + (inner - rowWidth) / 2d;
            double x = left + placed[rank] * (NodeWidth + ColumnGap);
            double y = Padding + rank * (NodeHeight + RowGap);
            placed[rank]++;

            // A pinned position wins over the rank layout; the canvas grows to fit either way.
            if (node.Position is { } pinned)
            {
                x = Math.Max(Padding, pinned.X);
                y = Math.Max(Padding, pinned.Y);
                widest = Math.Max(widest, x + NodeWidth + Padding);
                width = Math.Max(width, x + NodeWidth + Padding);
                height = Math.Max(height, y + NodeHeight + Padding);
            }

            IEffect? effect = Find(node.EffectId);
            Nodes.Add(new NodeViewModel(i, node, NodeLabels.For(node, TitleOf), effect is not null, _send, OpenParams)
            {
                X = x,
                Y = y,
            });
        }

        Edges = BuildEdges(graph);
        OnPropertyChanged(nameof(Edges));
        CanvasWidth = width;
        CanvasHeight = height;
    }

    /// <summary>
    /// [Command] Inserts a catalog effect just before the output, redraws and announces the new graph. A rejected
    /// edit keeps the current scene: a click must never leave the canvas and the engine out of step.
    /// </summary>
    public SceneGraph AddEffect(IEffect effect)
    {
        ArgumentNullException.ThrowIfNull(effect);

        SceneNode node = new(NextInstanceId(), NodeKind.Effect, effect.Id, Enabled: true, SceneNode.EmptyParams);
        SceneGraph updated;
        try
        {
            updated = SceneEdit.InsertBeforeOutput(_graph, node);
        }
        catch (SceneValidationException)
        {
            return _graph; // degenerate graph (no output node): the palette click does nothing, the show goes on
        }

        Load(updated);
        SceneChanged?.Invoke(updated);
        return updated;
    }

    /// <summary>[Command] Opens the <c>⚙</c> popover for one card.</summary>
    public void OpenParams(NodeViewModel node)
    {
        ArgumentNullException.ThrowIfNull(node);

        Params = new NodeParamsViewModel(node, Find(node.EffectId), _send, CloseParams, _routesFor, _setRoutes);
    }

    public void CloseParams() => Params = null;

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
        List<EdgeViewModel> edges = new(graph.Edges.Count);
        for (int i = 0; i < graph.Edges.Count; i++)
        {
            SceneEdge edge = graph.Edges[i];
            NodeViewModel? from = null;
            NodeViewModel? to = null;
            for (int n = 0; n < Nodes.Count; n++)
            {
                NodeViewModel candidate = Nodes[n];
                if (string.Equals(candidate.InstanceId, edge.FromInstanceId, StringComparison.Ordinal))
                    from = candidate;
                if (string.Equals(candidate.InstanceId, edge.ToInstanceId, StringComparison.Ordinal))
                    to = candidate;
            }

            if (from is null || to is null)
                continue;

            string? label = to.Kind == NodeKind.Merge ? (edge.ToPort + 1).ToString(CultureInfo.InvariantCulture) : null;
            edges.Add(new EdgeViewModel(
                from.X + from.Width / 2d, from.Y + from.Height,
                to.X + to.Width / 2d, to.Y,
                label));
        }

        return edges;
    }

    private string? TitleOf(string effectId) => Find(effectId)?.Title;

    // Defaults for a canvas built without a shell (tests, previews): no routes in, edits nowhere out.
    private static IReadOnlyList<Modulator> EmptyRoutes(string instanceId) => Array.Empty<Modulator>();

    private static void IgnoreRoutes(string instanceId, IReadOnlyList<Modulator> routes)
    {
    }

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
