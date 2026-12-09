using OpenVJ.Plugin.Contract;

namespace OpenVJ.Core.Scene;

/// <summary>One immutable scene snapshot stored in <see cref="SceneHistory"/>.</summary>
public sealed record SceneHistoryEntry(
    SceneGraph Graph,
    string? MergeKey,
    long TimestampMs,
    string? Label);

/// <summary>
/// Bounded, UI-independent Undo/Redo snapshot stack over immutable <see cref="SceneGraph"/> instances.
/// Supports continuous gesture transactions (<see cref="BeginGesture"/>/<see cref="CommitGesture"/>) and
/// time-windowed coalescing (<see cref="MergeKey"/>) for wheel/keyboard nudges while keeping structural edits atomic.
/// </summary>
public sealed class SceneHistory
{
    public const int DefaultCapacity = 100;
    public const long DefaultMergeWindowMs = 500;

    private readonly List<SceneHistoryEntry> _undo;
    private readonly List<SceneHistoryEntry> _redo = new();
    private readonly long _mergeWindowMs;

    private SceneGraph? _gestureBaseline;
    private string? _gestureLabel;
    private string? _lastMergeKey;
    private long _lastMergeTimestampMs;

    public SceneHistory(
        SceneGraph? initialGraph = null,
        int capacity = DefaultCapacity,
        long mergeWindowMs = DefaultMergeWindowMs)
    {
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity), "History capacity must be positive.");
        if (mergeWindowMs < 0)
            throw new ArgumentOutOfRangeException(nameof(mergeWindowMs), "Merge window cannot be negative.");

        Capacity = capacity;
        _mergeWindowMs = mergeWindowMs;
        _undo = new List<SceneHistoryEntry>(Math.Min(capacity, 16));
        Current = initialGraph ?? SceneGraph.Empty;
    }

    public int Capacity { get; }

    public SceneGraph Current { get; private set; }

    public int UndoCount => _undo.Count;

    public int RedoCount => _redo.Count;

    public bool CanUndo => _undo.Count > 0;

    public bool CanRedo => _redo.Count > 0;

    public bool HasActiveGesture => _gestureBaseline is not null;

    /// <summary>[Command] Resets both Undo/Redo stacks and any active gesture around <paramref name="initialGraph"/>.</summary>
    public void Reset(SceneGraph initialGraph)
    {
        ArgumentNullException.ThrowIfNull(initialGraph);

        _undo.Clear();
        _redo.Clear();
        _gestureBaseline = null;
        _gestureLabel = null;
        _lastMergeKey = null;
        _lastMergeTimestampMs = 0;
        Current = initialGraph;
    }

    /// <summary>
    /// [Command] Records a transition to <paramref name="nextGraph"/>. Returns false when <paramref name="nextGraph"/>
    /// is structurally identical to <see cref="Current"/>. Coalesces consecutive edits sharing a non-empty
    /// <paramref name="mergeKey"/> within the merge window so the pre-burst snapshot stays at the top of Undo.
    /// </summary>
    public bool Record(SceneGraph nextGraph, long timestampMs, string? mergeKey = null, string? label = null)
    {
        ArgumentNullException.ThrowIfNull(nextGraph);
        if (GraphEquals(nextGraph, Current))
            return false;

        _redo.Clear();
        _gestureBaseline = null;
        _gestureLabel = null;

        bool canCoalesce = !string.IsNullOrEmpty(mergeKey)
            && _undo.Count > 0
            && string.Equals(_lastMergeKey, mergeKey, StringComparison.Ordinal)
            && timestampMs >= _lastMergeTimestampMs
            && (timestampMs - _lastMergeTimestampMs) <= _mergeWindowMs;

        if (canCoalesce)
        {
            _lastMergeTimestampMs = timestampMs;
            Current = nextGraph;
            return true;
        }

        PushUndo(new SceneHistoryEntry(Current, mergeKey, timestampMs, label));
        _lastMergeKey = string.IsNullOrEmpty(mergeKey) ? null : mergeKey;
        _lastMergeTimestampMs = timestampMs;
        Current = nextGraph;
        return true;
    }

    /// <summary>[Command] Captures the baseline graph before a continuous pointer drag or slider sweep.</summary>
    public void BeginGesture(SceneGraph baseline, string? label = null)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        if (_gestureBaseline is not null)
            return;

        _gestureBaseline = baseline;
        _gestureLabel = label;
    }

    /// <summary>
    /// [Command] Commits a gesture as a single Undo step if <paramref name="nextGraph"/> differs from the captured
    /// baseline. Returns false when nothing changed.
    /// </summary>
    public bool CommitGesture(SceneGraph nextGraph, long timestampMs, string? label = null)
    {
        ArgumentNullException.ThrowIfNull(nextGraph);

        SceneGraph baseline = _gestureBaseline ?? Current;
        string? effectiveLabel = label ?? _gestureLabel;
        _gestureBaseline = null;
        _gestureLabel = null;
        _lastMergeKey = null;

        if (GraphEquals(nextGraph, baseline))
        {
            Current = nextGraph;
            return false;
        }

        _redo.Clear();
        PushUndo(new SceneHistoryEntry(baseline, MergeKey: null, timestampMs, effectiveLabel));
        Current = nextGraph;
        return true;
    }

    /// <summary>[Command] Discards an uncommitted gesture baseline without recording an Undo step.</summary>
    public void CancelGesture()
    {
        _gestureBaseline = null;
        _gestureLabel = null;
    }

    /// <summary>[Command] Restores the previous snapshot onto <paramref name="graph"/> when available.</summary>
    public bool TryUndo(out SceneGraph graph)
    {
        CancelGesture();
        _lastMergeKey = null;

        if (_undo.Count == 0)
        {
            graph = Current;
            return false;
        }

        int last = _undo.Count - 1;
        SceneHistoryEntry entry = _undo[last];
        _undo.RemoveAt(last);

        _redo.Add(new SceneHistoryEntry(Current, MergeKey: null, entry.TimestampMs, entry.Label));
        Current = entry.Graph;
        graph = Current;
        return true;
    }

    /// <summary>[Command] Reapplies the most recently undone snapshot onto <paramref name="graph"/> when available.</summary>
    public bool TryRedo(out SceneGraph graph)
    {
        CancelGesture();
        _lastMergeKey = null;

        if (_redo.Count == 0)
        {
            graph = Current;
            return false;
        }

        int last = _redo.Count - 1;
        SceneHistoryEntry entry = _redo[last];
        _redo.RemoveAt(last);

        PushUndo(new SceneHistoryEntry(Current, MergeKey: null, entry.TimestampMs, entry.Label));
        Current = entry.Graph;
        graph = Current;
        return true;
    }

    /// <summary>[Query] Structural equality over two <see cref="SceneGraph"/> snapshots.</summary>
    public static bool GraphEquals(SceneGraph? left, SceneGraph? right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left is null || right is null)
            return false;
        if (left.Nodes.Count != right.Nodes.Count
            || left.Edges.Count != right.Edges.Count
            || left.ControlEdges.Count != right.ControlEdges.Count)
        {
            return false;
        }

        for (int i = 0; i < left.Nodes.Count; i++)
        {
            if (!NodeEquals(left.Nodes[i], right.Nodes[i]))
                return false;
        }

        for (int i = 0; i < left.Edges.Count; i++)
        {
            if (left.Edges[i] != right.Edges[i])
                return false;
        }

        for (int i = 0; i < left.ControlEdges.Count; i++)
        {
            if (left.ControlEdges[i] != right.ControlEdges[i])
                return false;
        }

        return true;
    }

    private void PushUndo(SceneHistoryEntry entry)
    {
        if (_undo.Count >= Capacity)
            _undo.RemoveAt(0); // Ring eviction: keep the most recent Capacity steps.

        _undo.Add(entry);
    }

    private static bool NodeEquals(SceneNode a, SceneNode b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (!string.Equals(a.InstanceId, b.InstanceId, StringComparison.Ordinal)
            || a.Kind != b.Kind
            || !string.Equals(a.EffectId, b.EffectId, StringComparison.Ordinal)
            || a.Enabled != b.Enabled
            || a.Position != b.Position)
        {
            return false;
        }

        return ParamsEqual(a.Params, b.Params)
            && AssetsEqual(a.Assets, b.Assets)
            && ExposedEqual(a.ExposedParams, b.ExposedParams);
    }

    private static bool ParamsEqual(IReadOnlyDictionary<string, ParamValue> a, IReadOnlyDictionary<string, ParamValue> b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a.Count != b.Count)
            return false;

        foreach (KeyValuePair<string, ParamValue> kv in a)
        {
            if (!b.TryGetValue(kv.Key, out ParamValue other) || kv.Value != other)
                return false;
        }

        return true;
    }

    private static bool AssetsEqual(IReadOnlyDictionary<string, string>? a, IReadOnlyDictionary<string, string>? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        int countA = a?.Count ?? 0;
        int countB = b?.Count ?? 0;
        if (countA != countB)
            return false;
        if (countA == 0)
            return true;

        foreach (KeyValuePair<string, string> kv in a!)
        {
            if (!b!.TryGetValue(kv.Key, out string? other) || !string.Equals(kv.Value, other, StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    private static bool ExposedEqual(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        int countA = a?.Count ?? 0;
        int countB = b?.Count ?? 0;
        if (countA != countB)
            return false;

        for (int i = 0; i < countA; i++)
        {
            if (!string.Equals(a![i], b![i], StringComparison.Ordinal))
                return false;
        }

        return true;
    }
}
