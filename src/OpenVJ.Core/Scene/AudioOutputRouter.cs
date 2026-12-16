namespace OpenVJ.Core.Scene;

/// <summary>Resolved source flavor of an active audio playback / output mix route.</summary>
public enum AudioRouteSourceKind
{
    VideoFile,
    CaptureDevice,
    ProcessLoopback,
    SystemLoopback,
    AudioFile,
}

/// <summary>
/// Resolved mix contribution of one audio stream reaching at least one enabled <c>core.output</c> node.
/// Duplicate occurrences across multiple outputs or redundant cables collapse via <c>Max</c> gain.
/// </summary>
public readonly record struct AudioOutputRoute(
    string StreamKey,
    AudioRouteSourceKind SourceKind,
    string? Target,
    string DeckTag,
    float OutputGain,
    float ViewportGain);

/// <summary>
/// Functional Core router resolving which audio streams reach enabled <c>NodeKind.Output</c> nodes across awake
/// A/B decks and crossfader position, honoring per-node <c>viewportMute</c>, output <c>audio</c> toggles,
/// cross-output deduplication (<c>Max</c>), and speaker feedback prevention for loopback sources.
/// </summary>
public sealed class AudioOutputRouter
{
    private readonly Dictionary<string, SceneNode> _nodesById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _mergedIndex = new(StringComparer.Ordinal);
    private readonly Queue<(string NodeId, bool MutedPath)> _videoQueue = new();
    private readonly Dictionary<string, bool> _visitedVideo = new(StringComparer.Ordinal);
    private readonly HashSet<string> _visitedControl = new(StringComparer.Ordinal);

    /// <summary>
    /// [Command] Computes active output & viewport mix routes into <paramref name="destination"/> using scratch buffers
    /// so repeated scene evaluations minimize heap churn.
    /// </summary>
    public void Resolve((SceneGraph? DeckA, SceneGraph? DeckB) awakeGraphs, float crossfader, List<AudioOutputRoute> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        destination.Clear();
        _mergedIndex.Clear();

        float clampedFader = float.IsFinite(crossfader) ? Math.Clamp(crossfader, 0f, 1f) : 0f;
        float weightA = 1f - clampedFader;
        float weightB = clampedFader;

        if (awakeGraphs.DeckA is { } deckA && weightA > 0f)
            ResolveDeck("A", deckA, weightA, destination);
        if (awakeGraphs.DeckB is { } deckB && weightB > 0f)
            ResolveDeck("B", deckB, weightB, destination);
    }

    private void ResolveDeck(string deckTag, SceneGraph graph, float deckWeight, List<AudioOutputRoute> destination)
    {
        _nodesById.Clear();
        IReadOnlyList<SceneNode> nodes = graph.Nodes;
        for (int i = 0; i < nodes.Count; i++)
            _nodesById[nodes[i].InstanceId] = nodes[i];

        for (int i = 0; i < nodes.Count; i++)
        {
            SceneNode outNode = nodes[i];
            if (outNode.Kind != NodeKind.Output || !OutputNodeCatalog.IsAudioEnabled(outNode))
                continue;

            bool outViewportMuted = AudioStreamKey.IsViewportMuted(outNode);
            CollectVideoChainRoutes(deckTag, graph, outNode.InstanceId, deckWeight, outViewportMuted, destination);
            CollectExplicitOutputAudioRoutes(deckTag, graph, outNode.InstanceId, deckWeight, outViewportMuted, destination);
        }
    }

    private void CollectVideoChainRoutes(
        string deckTag,
        SceneGraph graph,
        string outputNodeId,
        float deckWeight,
        bool outputViewportMuted,
        List<AudioOutputRoute> destination)
    {
        _videoQueue.Clear();
        _visitedVideo.Clear();
        _videoQueue.Enqueue((outputNodeId, outputViewportMuted));

        IReadOnlyList<SceneEdge> edges = graph.Edges;
        while (_videoQueue.Count > 0)
        {
            (string currentId, bool pathMuted) = _videoQueue.Dequeue();
            if (!_nodesById.TryGetValue(currentId, out SceneNode? node))
                continue;

            bool mutedHere = pathMuted || AudioStreamKey.IsViewportMuted(node);
            if (_visitedVideo.TryGetValue(currentId, out bool prevMuted))
            {
                // Re-explore only if we discovered an unmuted path where the prior visit was muted.
                if (!prevMuted || mutedHere)
                    continue;
            }
            _visitedVideo[currentId] = mutedHere;

            if (node.Enabled && TryResolveVideoNodeAudio(deckTag, node, out string streamKey, out string? target))
            {
                float viewportGain = mutedHere ? 0f : deckWeight;
                MergeRoute(streamKey, AudioRouteSourceKind.VideoFile, target, deckTag, deckWeight, viewportGain, destination);
            }

            // Disabled effects act as passthroughs in GraphScheduler; disabled sources stop here.
            if (node.Kind == NodeKind.Source && !node.Enabled)
                continue;

            for (int e = 0; e < edges.Count; e++)
            {
                SceneEdge edge = edges[e];
                if (string.Equals(edge.ToInstanceId, currentId, StringComparison.Ordinal))
                    _videoQueue.Enqueue((edge.FromInstanceId, mutedHere));
            }
        }
    }

    private void CollectExplicitOutputAudioRoutes(
        string deckTag,
        SceneGraph graph,
        string outputNodeId,
        float deckWeight,
        bool outputViewportMuted,
        List<AudioOutputRoute> destination)
    {
        IReadOnlyList<ControlEdge> controlEdges = graph.ControlEdges;
        for (int i = 0; i < controlEdges.Count; i++)
        {
            ControlEdge edge = controlEdges[i];
            if (edge.Bypass
                || !string.Equals(edge.ToInstanceId, outputNodeId, StringComparison.Ordinal)
                || !string.Equals(edge.ToTargetId, "spectrum", StringComparison.Ordinal))
            {
                continue;
            }

            _visitedControl.Clear();
            ResolveControlAudioProducer(
                deckTag, graph, edge.FromInstanceId, deckWeight, outputViewportMuted, destination);
        }
    }

    private void ResolveControlAudioProducer(
        string deckTag,
        SceneGraph graph,
        string startNodeId,
        float deckWeight,
        bool pathMuted,
        List<AudioOutputRoute> destination)
    {
        string currentId = startNodeId;
        bool muted = pathMuted;
        IReadOnlyList<ControlEdge> edges = graph.ControlEdges;

        for (int hop = 0; hop < 8; hop++)
        {
            if (!_visitedControl.Add(currentId) || !_nodesById.TryGetValue(currentId, out SceneNode? node) || !node.Enabled)
                return;

            muted |= AudioStreamKey.IsViewportMuted(node);

            if (TryResolveVideoNodeAudio(deckTag, node, out string videoKey, out string? videoPath))
            {
                float viewportGain = muted ? 0f : deckWeight;
                MergeRoute(videoKey, AudioRouteSourceKind.VideoFile, videoPath, deckTag, deckWeight, viewportGain, destination);
                return;
            }

            if (node.Kind == NodeKind.Source)
            {
                string? linkedCapture = node.AssetOf(AudioStreamKey.TargetAssetKey);
                if (!string.IsNullOrWhiteSpace(linkedCapture))
                {
                    string camKey = AudioStreamKey.ForCamera(node.EffectId, linkedCapture);
                    float viewportGain = muted ? 0f : deckWeight;
                    MergeRoute(camKey, AudioRouteSourceKind.CaptureDevice, linkedCapture.Trim(), deckTag, deckWeight, viewportGain, destination);
                }
                return;
            }

            if (string.Equals(node.EffectId, ControlNodeCatalog.AudioFileId, StringComparison.Ordinal))
            {
                string? audioRaw = node.AssetOf(AssetPathKey.PathParamId);
                string audioPath = AssetPathKey.Canonicalize(audioRaw);
                if (audioPath.Length == 0)
                    return;

                string fileKey = AudioStreamKey.ForAudioFile(deckTag, node.InstanceId, audioPath);
                float viewportGain = muted ? 0f : deckWeight;
                MergeRoute(fileKey, AudioRouteSourceKind.AudioFile, audioPath, deckTag, deckWeight, viewportGain, destination);
                return;
            }

            if (string.Equals(node.EffectId, ControlNodeCatalog.AudioInId, StringComparison.Ordinal)
                || string.Equals(node.EffectId, ControlNodeCatalog.AudioExtractId, StringComparison.Ordinal)
                || string.Equals(node.EffectId, ControlNodeCatalog.AudioReactId, StringComparison.Ordinal)
                || string.Equals(node.EffectId, ControlNodeCatalog.BeatReactId, StringComparison.Ordinal))
            {
                string? upstreamId = FindSpectrumProducerId(edges, node.InstanceId);
                AudioSourceMode mode = AudioStreamKey.ResolveMode(node);
                bool cableOverridesMode = node.EffectId is ControlNodeCatalog.AudioReactId or ControlNodeCatalog.BeatReactId;
                bool followUpstream = mode == AudioSourceMode.FromNode
                    || (cableOverridesMode ? upstreamId is not null : mode == AudioSourceMode.Auto && upstreamId is not null);
                if (!followUpstream)
                {
                    string key = AudioStreamKey.ResolveOwnStreamKey(deckTag, node);
                    if (string.IsNullOrEmpty(key))
                        return;

                    string? target = node.AssetOf(AudioStreamKey.TargetAssetKey);
                    AudioRouteSourceKind sourceKind = mode switch
                    {
                        AudioSourceMode.Process => AudioRouteSourceKind.ProcessLoopback,
                        AudioSourceMode.Capture => AudioRouteSourceKind.CaptureDevice,
                        _ => AudioRouteSourceKind.SystemLoopback,
                    };

                    // Loopback modes already play in Windows output speakers; keep ViewportGain=0 to prevent echo/comb-filtering.
                    float viewportGain = sourceKind == AudioRouteSourceKind.CaptureDevice && !muted ? deckWeight : 0f;
                    MergeRoute(key, sourceKind, target, deckTag, deckWeight, viewportGain, destination);
                    return;
                }

                if (upstreamId is null)
                    return;
                currentId = upstreamId;
                continue;
            }

            return;
        }
    }

    private static string? FindSpectrumProducerId(IReadOnlyList<ControlEdge> edges, string targetNodeId)
    {
        for (int e = 0; e < edges.Count; e++)
        {
            ControlEdge edge = edges[e];
            if (!edge.Bypass
                && string.Equals(edge.ToInstanceId, targetNodeId, StringComparison.Ordinal)
                && string.Equals(edge.ToTargetId, "spectrum", StringComparison.Ordinal))
            {
                return edge.FromInstanceId;
            }
        }

        return null;
    }

    private static bool TryResolveVideoNodeAudio(
        string deckTag, SceneNode node, out string streamKey, out string? targetPath)
    {
        if (node.Kind == NodeKind.Source && node.EffectId.StartsWith("src.file:", StringComparison.OrdinalIgnoreCase))
        {
            string raw = node.EffectId["src.file:".Length..];
            string canonical = AssetPathKey.Canonicalize(raw);
            if (!string.IsNullOrEmpty(canonical))
            {
                streamKey = AudioStreamKey.ForVideoFile(canonical);
                targetPath = canonical;
                return true;
            }
        }
        else if (node.Kind == NodeKind.Effect
            && string.Equals(node.EffectId, AssetPathKey.VideoLoopEffectId, StringComparison.Ordinal))
        {
            string? raw = node.AssetOf(AssetPathKey.PathParamId);
            string canonical = AssetPathKey.Canonicalize(raw);
            if (!string.IsNullOrEmpty(canonical))
            {
                streamKey = AudioStreamKey.ForVideoLoop(deckTag, node.InstanceId, canonical);
                targetPath = canonical;
                return true;
            }
        }

        streamKey = string.Empty;
        targetPath = null;
        return false;
    }

    private void MergeRoute(
        string streamKey,
        AudioRouteSourceKind sourceKind,
        string? target,
        string deckTag,
        float outputGain,
        float viewportGain,
        List<AudioOutputRoute> destination)
    {
        if (_mergedIndex.TryGetValue(streamKey, out int idx))
        {
            AudioOutputRoute existing = destination[idx];
            destination[idx] = existing with
            {
                OutputGain = MathF.Max(existing.OutputGain, outputGain),
                ViewportGain = MathF.Max(existing.ViewportGain, viewportGain),
            };
            return;
        }

        _mergedIndex[streamKey] = destination.Count;
        destination.Add(new AudioOutputRoute(streamKey, sourceKind, target, deckTag, outputGain, viewportGain));
    }
}
