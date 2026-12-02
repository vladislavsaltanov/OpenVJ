using OpenVJ.Core.Scene;
using OpenVJ.Platform.Contract;

namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// Render-thread reconciler that derives desired <see cref="AudioStreamRequest"/>s from awake A/B scene graphs
/// and active media sources only on graph/source reference changes (zero per-frame heap allocations in steady state).
/// </summary>
internal sealed class AudioStreamSession
{
    private const string SpectrumPortId = "spectrum";

    private readonly IAudioStreamHost? _host;
    private readonly Func<string, AudioPlaybackState> _readFilePlayback;
    private readonly Func<string, AudioPlaybackState> _readVideoLoopPlayback;

    private readonly List<AudioStreamRequest> _requests = [];
    private readonly Dictionary<string, SceneNode> _nodesA = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SceneNode> _nodesB = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _visitedNodes = new(StringComparer.Ordinal);

    private SceneGraph? _lastDeckA;
    private SceneGraph? _lastDeckB;
    private string? _lastFileSourceId;
    private bool _hasLastState;

    public AudioStreamSession(
        IAudioStreamHost? host,
        Func<string, AudioPlaybackState> readFilePlayback,
        Func<string, AudioPlaybackState> readVideoLoopPlayback)
    {
        _host = host;
        _readFilePlayback = readFilePlayback ?? throw new ArgumentNullException(nameof(readFilePlayback));
        _readVideoLoopPlayback = readVideoLoopPlayback ?? throw new ArgumentNullException(nameof(readVideoLoopPlayback));
    }

    /// <summary>
    /// [Command] Reconciles active OS/video audio streams whenever awake deck graphs or the open file changes.
    /// Returns without allocating when graph references and file ID are unchanged.
    /// </summary>
    public void Reconcile((SceneGraph? DeckA, SceneGraph? DeckB) awakeGraphs, string activeFileSourceId)
    {
        if (_host is null)
            return;

        string normalizedFileId = activeFileSourceId ?? string.Empty;
        if (_hasLastState
            && ReferenceEquals(awakeGraphs.DeckA, _lastDeckA)
            && ReferenceEquals(awakeGraphs.DeckB, _lastDeckB)
            && string.Equals(normalizedFileId, _lastFileSourceId, StringComparison.Ordinal))
        {
            return;
        }

        _lastDeckA = awakeGraphs.DeckA;
        _lastDeckB = awakeGraphs.DeckB;
        _lastFileSourceId = normalizedFileId;
        _hasLastState = true;

        _requests.Clear();
        _seenKeys.Clear();

        if (awakeGraphs.DeckA is { } deckA)
            CollectDeckStreams("A", deckA, _nodesA);
        if (awakeGraphs.DeckB is { } deckB)
            CollectDeckStreams("B", deckB, _nodesB);

        _host.SyncStreams(_requests);
    }

    /// <summary>[Command] Tears down all reconciled streams (e.g. entering deterministic offline render).</summary>
    public void ClearStreams()
    {
        if (_host is null)
            return;

        _hasLastState = false;
        _lastDeckA = null;
        _lastDeckB = null;
        _lastFileSourceId = null;
        _requests.Clear();
        _host.SyncStreams(_requests);
    }

    private void CollectDeckStreams(string deckTag, SceneGraph graph, Dictionary<string, SceneNode> nodeIndex)
    {
        nodeIndex.Clear();
        IReadOnlyList<SceneNode> nodes = graph.Nodes;
        for (int i = 0; i < nodes.Count; i++)
            nodeIndex[nodes[i].InstanceId] = nodes[i];

        for (int i = 0; i < nodes.Count; i++)
        {
            SceneNode node = nodes[i];
            if (!node.Enabled)
                continue;

            if (string.Equals(node.EffectId, ControlNodeCatalog.AudioInId, StringComparison.Ordinal))
            {
                TryAddOwnStreamRequest(deckTag, node);
            }
            else if (string.Equals(node.EffectId, ControlNodeCatalog.AudioExtractId, StringComparison.Ordinal))
            {
                AudioSourceMode mode = AudioStreamKey.ResolveMode(node);
                if (mode != AudioSourceMode.FromNode)
                    TryAddOwnStreamRequest(deckTag, node);
                else
                    TryAddUpstreamNodeRequest(deckTag, graph, nodeIndex, node);
            }
        }
    }

    private void TryAddOwnStreamRequest(string deckTag, SceneNode node)
    {
        string streamKey = AudioStreamKey.ResolveOwnStreamKey(deckTag, node);
        if (string.IsNullOrEmpty(streamKey) || !_seenKeys.Add(streamKey))
            return;

        AudioSourceMode mode = AudioStreamKey.ResolveMode(node);
        string? target = ReadTargetAsset(node);
        switch (mode)
        {
            case AudioSourceMode.Loopback:
                _requests.Add(new AudioStreamRequest(streamKey, AudioStreamKind.SystemLoopback, target));
                break;

            case AudioSourceMode.Capture:
                _requests.Add(new AudioStreamRequest(streamKey, AudioStreamKind.CaptureDevice, target));
                break;

            case AudioSourceMode.Process when !string.IsNullOrWhiteSpace(target):
                _requests.Add(new AudioStreamRequest(streamKey, AudioStreamKind.ProcessLoopback, target));
                break;
        }
    }

    private void TryAddUpstreamNodeRequest(
        string deckTag, SceneGraph graph, Dictionary<string, SceneNode> nodeIndex, SceneNode extractNode)
    {
        _visitedNodes.Clear();
        SceneNode? producer = FindSpectrumProducer(graph, nodeIndex, extractNode.InstanceId);
        if (producer is null || !producer.Enabled)
            return;

        if (string.Equals(producer.EffectId, ControlNodeCatalog.AudioInId, StringComparison.Ordinal))
        {
            TryAddOwnStreamRequest(deckTag, producer);
            return;
        }

        if (producer.EffectId.StartsWith(SceneRenderer.FileSourcePrefix, StringComparison.Ordinal))
        {
            string rawPath = producer.EffectId[SceneRenderer.FileSourcePrefix.Length..];
            if (string.IsNullOrWhiteSpace(rawPath))
                return;

            string canonicalPath = AssetPathKey.Canonicalize(rawPath);
            string streamKey = AudioStreamKey.ForVideoFile(canonicalPath);
            if (_seenKeys.Add(streamKey))
            {
                _requests.Add(new AudioStreamRequest(
                    streamKey,
                    AudioStreamKind.VideoFile,
                    canonicalPath,
                    () => _readFilePlayback(streamKey)));
            }
            return;
        }

        if (producer.Kind == NodeKind.Source)
        {
            string? linkedCaptureId = ReadTargetAsset(producer);
            if (!string.IsNullOrWhiteSpace(linkedCaptureId))
            {
                string streamKey = AudioStreamKey.ForCamera(producer.EffectId, linkedCaptureId);
                if (_seenKeys.Add(streamKey))
                    _requests.Add(new AudioStreamRequest(streamKey, AudioStreamKind.CaptureDevice, linkedCaptureId));
            }
            return;
        }

        if (string.Equals(producer.EffectId, AssetPathKey.VideoLoopEffectId, StringComparison.Ordinal))
        {
            string? rawPath = producer.AssetOf(AssetPathKey.PathParamId);
            if (string.IsNullOrWhiteSpace(rawPath))
                return;

            string canonicalPath = AssetPathKey.Canonicalize(rawPath);
            string streamKey = AudioStreamKey.ForVideoLoop(deckTag, producer.InstanceId, canonicalPath);
            if (_seenKeys.Add(streamKey))
            {
                string loopSourceKey = AssetPathKey.VideoLoopSourceKey(deckTag, producer.InstanceId, canonicalPath);
                _requests.Add(new AudioStreamRequest(
                    streamKey,
                    AudioStreamKind.VideoFile,
                    canonicalPath,
                    () => _readVideoLoopPlayback(loopSourceKey)));
            }
        }
    }

    private SceneNode? FindSpectrumProducer(
        SceneGraph graph, Dictionary<string, SceneNode> nodeIndex, string targetNodeId)
    {
        string currentId = targetNodeId;
        IReadOnlyList<ControlEdge> edges = graph.ControlEdges;

        // Follow at most a few hops so accidental cycles or deep chains resolve fast without recursion overhead.
        for (int hop = 0; hop < 8; hop++)
        {
            if (!_visitedNodes.Add(currentId))
                return null;

            SceneNode? upstream = null;
            for (int i = 0; i < edges.Count; i++)
            {
                ControlEdge edge = edges[i];
                if (!string.Equals(edge.ToInstanceId, currentId, StringComparison.Ordinal)
                    || !string.Equals(edge.ToTargetId, SpectrumPortId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (nodeIndex.TryGetValue(edge.FromInstanceId, out SceneNode? candidate))
                {
                    upstream = candidate;
                    break;
                }
            }

            if (upstream is null)
                return null;

            if (string.Equals(upstream.EffectId, ControlNodeCatalog.AudioExtractId, StringComparison.Ordinal)
                && AudioStreamKey.ResolveMode(upstream) == AudioSourceMode.FromNode)
            {
                currentId = upstream.InstanceId;
                continue;
            }

            return upstream;
        }

        return null;
    }

    private static string? ReadTargetAsset(SceneNode node)
        => node.Assets is not null
           && node.Assets.TryGetValue(AudioStreamKey.TargetAssetKey, out string? value)
           && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;
}
