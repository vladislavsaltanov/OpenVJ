using OpenVJ.Audio;
using OpenVJ.Core.Scene;
using OpenVJ.Platform.Contract;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// Render-thread reconciler that derives desired <see cref="AudioStreamRequest"/>s and <see cref="AudioOutputMixer"/>
/// playback routes from awake A/B scene graphs, active media sources, and deck crossfader weights with zero
/// per-frame heap allocations in steady state.
/// </summary>
internal sealed class AudioStreamSession
{
    private const string SpectrumPortId = "spectrum";

    private readonly IAudioStreamHost? _host;
    private readonly Func<string, AudioPlaybackState> _readFilePlayback;
    private readonly Func<string, AudioPlaybackState> _readVideoLoopPlayback;
    private readonly AudioOutputMixer? _outputMixer;

    private readonly AudioOutputRouter _outputRouter = new();
    private readonly List<AudioOutputRoute> _routes = [];
    private readonly List<AudioOutputSlotSpec> _mixerSpecs = [];
    private readonly List<AudioStreamRequest> _requests = [];
    private readonly List<AudioStreamRequest> _lastSyncedRequests = [];
    private readonly Dictionary<string, (string LookupKey, Func<AudioPlaybackState> Callback)> _playbackDelegates =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, AudioFileOptionState> _audioFileStates = new(StringComparer.Ordinal);
    private readonly List<string> _staleDelegateKeys = [];
    private readonly Dictionary<string, SceneNode> _nodesA = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SceneNode> _nodesB = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _visitedNodes = new(StringComparer.Ordinal);

    private SceneGraph? _lastDeckA;
    private SceneGraph? _lastDeckB;
    private string? _lastFileSourceId;
    private float _lastCrossfader = float.NaN;
    private bool _hasLastState;
    private bool _hasSyncedHost;

    public AudioStreamSession(
        IAudioStreamHost? host,
        Func<string, AudioPlaybackState> readFilePlayback,
        Func<string, AudioPlaybackState> readVideoLoopPlayback,
        AudioOutputMixer? outputMixer = null)
    {
        _host = host;
        _readFilePlayback = readFilePlayback ?? throw new ArgumentNullException(nameof(readFilePlayback));
        _readVideoLoopPlayback = readVideoLoopPlayback ?? throw new ArgumentNullException(nameof(readVideoLoopPlayback));
        _outputMixer = outputMixer;
    }

    /// <summary>
    /// [Command] Reconciles active OS/video audio streams and Output mixer routes whenever awake deck graphs,
    /// the open video file, or crossfader position changes. Allocates zero heap bytes when unchanged.
    /// </summary>
    public void Reconcile((SceneGraph? DeckA, SceneGraph? DeckB) awakeGraphs, string activeFileSourceId, float crossfader = 0f)
    {
        if (_host is null && _outputMixer is null)
            return;

        string normalizedFileId = activeFileSourceId ?? string.Empty;
        float clampedFader = float.IsFinite(crossfader) ? Math.Clamp(crossfader, 0f, 1f) : 0f;

        bool graphChanged = !_hasLastState
            || !ReferenceEquals(awakeGraphs.DeckA, _lastDeckA)
            || !ReferenceEquals(awakeGraphs.DeckB, _lastDeckB)
            || !string.Equals(normalizedFileId, _lastFileSourceId, StringComparison.Ordinal);

        bool faderChanged = !_hasLastState || MathF.Abs(clampedFader - _lastCrossfader) > 1e-4f;

        if (!graphChanged && !faderChanged)
            return;

        _lastDeckA = awakeGraphs.DeckA;
        _lastDeckB = awakeGraphs.DeckB;
        _lastFileSourceId = normalizedFileId;
        _lastCrossfader = clampedFader;
        _hasLastState = true;

        if (_outputMixer is not null)
        {
            _outputRouter.Resolve(awakeGraphs, clampedFader, _routes);
            _mixerSpecs.Clear();
            for (int i = 0; i < _routes.Count; i++)
            {
                AudioOutputRoute r = _routes[i];
                _mixerSpecs.Add(new AudioOutputSlotSpec(r.StreamKey, r.OutputGain, r.ViewportGain));
            }
            _outputMixer.SyncRoutes(_mixerSpecs);
        }

        if (!graphChanged || _host is null)
            return;

        _requests.Clear();
        _seenKeys.Clear();

        if (awakeGraphs.DeckA is { } deckA)
            CollectDeckStreams("A", deckA, _nodesA);
        if (awakeGraphs.DeckB is { } deckB)
            CollectDeckStreams("B", deckB, _nodesB);

        // Also start analyzers/decoders for streams routed implicitly via video chains to enabled Output nodes.
        if (_outputMixer is not null)
        {
            for (int i = 0; i < _routes.Count; i++)
                TryAddOutputRouteRequest(_routes[i]);
        }

        PrunePlaybackDelegates();
        PruneAudioFileStates();
        if (_hasSyncedHost && RequestsMatch(_requests, _lastSyncedRequests))
            return;

        _lastSyncedRequests.Clear();
        _lastSyncedRequests.AddRange(_requests);
        _hasSyncedHost = true;
        _host.SyncStreams(_requests);
    }

    /// <summary>[Command] Tears down all reconciled streams and silences Output mix routes.</summary>
    public void ClearStreams()
    {
        _hasLastState = false;
        _hasSyncedHost = false;
        _lastDeckA = null;
        _lastDeckB = null;
        _lastFileSourceId = null;
        _lastCrossfader = float.NaN;
        _routes.Clear();
        _mixerSpecs.Clear();
        _lastSyncedRequests.Clear();
        _playbackDelegates.Clear();
        _audioFileStates.Clear();
        _outputMixer?.SyncRoutes(_mixerSpecs);

        if (_host is null)
            return;

        _requests.Clear();
        _host.SyncStreams(_requests);
    }

    private void TryAddOutputRouteRequest(in AudioOutputRoute route)
    {
        if (string.IsNullOrEmpty(route.StreamKey) || !_seenKeys.Add(route.StreamKey))
            return;

        switch (route.SourceKind)
        {
            case AudioRouteSourceKind.VideoFile when !string.IsNullOrWhiteSpace(route.Target):
            {
                string key = route.StreamKey;
                string canonicalPath = route.Target;
                if (key.StartsWith("src.loop:", StringComparison.Ordinal))
                {
                    int deckPrefixEnd = "src.loop:".Length;
                    int nextColon = key.IndexOf(':', deckPrefixEnd);
                    int thirdColon = nextColon >= 0 ? key.IndexOf(':', nextColon + 1) : -1;
                    if (nextColon > deckPrefixEnd && thirdColon > nextColon)
                    {
                        string deckTag = key[deckPrefixEnd..nextColon];
                        string instanceId = key[(nextColon + 1)..thirdColon];
                        string loopSourceKey = AssetPathKey.VideoLoopSourceKey(deckTag, instanceId, canonicalPath);
                        _requests.Add(new AudioStreamRequest(
                            key, AudioStreamKind.VideoFile, canonicalPath,
                            GetOrAddPlaybackDelegate(key, loopSourceKey, isLoop: true)));
                    }
                }
                else
                {
                    _requests.Add(new AudioStreamRequest(
                        key, AudioStreamKind.VideoFile, canonicalPath,
                        GetOrAddPlaybackDelegate(key, key, isLoop: false)));
                }
                break;
            }

            case AudioRouteSourceKind.CaptureDevice:
                _requests.Add(new AudioStreamRequest(route.StreamKey, AudioStreamKind.CaptureDevice, route.Target));
                break;

            case AudioRouteSourceKind.ProcessLoopback when !string.IsNullOrWhiteSpace(route.Target):
                _requests.Add(new AudioStreamRequest(route.StreamKey, AudioStreamKind.ProcessLoopback, route.Target));
                break;

            case AudioRouteSourceKind.SystemLoopback:
                _requests.Add(new AudioStreamRequest(route.StreamKey, AudioStreamKind.SystemLoopback, route.Target));
                break;

            case AudioRouteSourceKind.AudioFile when !string.IsNullOrWhiteSpace(route.Target):
            {
                if (!_audioFileStates.TryGetValue(route.StreamKey, out AudioFileOptionState? state))
                {
                    state = new AudioFileOptionState();
                    _audioFileStates[route.StreamKey] = state;
                }
                _requests.Add(new AudioStreamRequest(
                    route.StreamKey, AudioStreamKind.AudioFile, route.Target,
                    ReadAudioFileOptions: state.Snapshot));
                break;
            }
        }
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
            else if (string.Equals(node.EffectId, ControlNodeCatalog.AudioFileId, StringComparison.Ordinal))
            {
                string canonical = AssetPathKey.Canonicalize(node.AssetOf(AssetPathKey.PathParamId));
                if (canonical.Length > 0)
                    TryAddAudioFileRequest(deckTag, node, canonical);
            }
            else if (string.Equals(node.EffectId, ControlNodeCatalog.AudioExtractId, StringComparison.Ordinal)
                || string.Equals(node.EffectId, ControlNodeCatalog.AudioReactId, StringComparison.Ordinal)
                || string.Equals(node.EffectId, ControlNodeCatalog.BeatReactId, StringComparison.Ordinal))
            {
                AudioSourceMode mode = AudioStreamKey.ResolveMode(node);
                bool cableOverridesMode = node.EffectId is ControlNodeCatalog.AudioReactId or ControlNodeCatalog.BeatReactId;
                bool followUpstream = mode == AudioSourceMode.FromNode
                    || (cableOverridesMode && HasSpectrumInput(graph, node.InstanceId));
                if (followUpstream)
                    TryAddUpstreamNodeRequest(deckTag, graph, nodeIndex, node);
                else
                    TryAddOwnStreamRequest(deckTag, node);
            }
        }
    }

    private bool HasSpectrumInput(SceneGraph graph, string nodeId)
    {
        IReadOnlyList<ControlEdge> edges = graph.ControlEdges;
        for (int i = 0; i < edges.Count; i++)
        {
            ControlEdge edge = edges[i];
            if (!edge.Bypass
                && string.Equals(edge.ToInstanceId, nodeId, StringComparison.Ordinal)
                && string.Equals(edge.ToTargetId, SpectrumPortId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private void TryAddAudioFileRequest(string deckTag, SceneNode node, string canonicalPath)
    {
        string streamKey = AudioStreamKey.ForAudioFile(deckTag, node.InstanceId, canonicalPath);
        if (string.IsNullOrEmpty(streamKey))
            return;

        if (!_audioFileStates.TryGetValue(streamKey, out AudioFileOptionState? state))
        {
            state = new AudioFileOptionState();
            _audioFileStates[streamKey] = state;
        }
        state.Update(ReadAudioFileOptions(node));

        if (!_seenKeys.Add(streamKey))
            return;

        _requests.Add(new AudioStreamRequest(
            streamKey, AudioStreamKind.AudioFile, canonicalPath,
            ReadAudioFileOptions: state.Snapshot));
    }

    private static AudioFileOptions ReadAudioFileOptions(SceneNode node)
    {
        bool play = ReadToggle(node, "play", fallback: true);
        bool loop = ReadToggle(node, "loop", fallback: true);
        float volume = Math.Clamp(ReadFloat(node, "volume", fallback: 1f), 0f, 2f);
        float startSeconds = Math.Clamp(ReadFloat(node, "startSec", fallback: 0f), 0f, 3600f);
        return new AudioFileOptions(play, loop, volume, startSeconds);
    }

    private static bool ReadToggle(SceneNode node, string paramId, bool fallback)
    {
        if (node.Params is null || !node.Params.TryGetValue(paramId, out ParamValue value) || !float.IsFinite(value.X))
            return fallback;
        return value.X >= 0.5f;
    }

    private static float ReadFloat(SceneNode node, string paramId, float fallback)
    {
        if (node.Params is null || !node.Params.TryGetValue(paramId, out ParamValue value) || !float.IsFinite(value.X))
            return fallback;
        return value.X;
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
            case AudioSourceMode.Auto:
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

        if (string.Equals(producer.EffectId, ControlNodeCatalog.AudioFileId, StringComparison.Ordinal))
        {
            string canonical = AssetPathKey.Canonicalize(producer.AssetOf(AssetPathKey.PathParamId));
            if (canonical.Length > 0)
                TryAddAudioFileRequest(deckTag, producer, canonical);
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
                    GetOrAddPlaybackDelegate(streamKey, streamKey, isLoop: false)));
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
                    GetOrAddPlaybackDelegate(streamKey, loopSourceKey, isLoop: true)));
            }
        }
    }

    private SceneNode? FindSpectrumProducer(
        SceneGraph graph, Dictionary<string, SceneNode> nodeIndex, string targetNodeId)
    {
        string currentId = targetNodeId;
        IReadOnlyList<ControlEdge> edges = graph.ControlEdges;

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

    private Func<AudioPlaybackState> GetOrAddPlaybackDelegate(string streamKey, string lookupKey, bool isLoop)
    {
        if (_playbackDelegates.TryGetValue(streamKey, out (string LookupKey, Func<AudioPlaybackState> Callback) cached)
            && string.Equals(cached.LookupKey, lookupKey, StringComparison.Ordinal))
        {
            return cached.Callback;
        }

        Func<AudioPlaybackState> callback = isLoop
            ? () => _readVideoLoopPlayback(lookupKey)
            : () => _readFilePlayback(lookupKey);
        _playbackDelegates[streamKey] = (lookupKey, callback);
        return callback;
    }

    private void PrunePlaybackDelegates()
    {
        if (_playbackDelegates.Count == 0)
            return;

        _staleDelegateKeys.Clear();
        foreach (string key in _playbackDelegates.Keys)
        {
            if (!_seenKeys.Contains(key))
                _staleDelegateKeys.Add(key);
        }

        for (int i = 0; i < _staleDelegateKeys.Count; i++)
            _playbackDelegates.Remove(_staleDelegateKeys[i]);
    }

    private void PruneAudioFileStates()
    {
        if (_audioFileStates.Count == 0)
            return;

        _staleDelegateKeys.Clear();
        foreach (string key in _audioFileStates.Keys)
        {
            if (!_seenKeys.Contains(key))
                _staleDelegateKeys.Add(key);
        }

        for (int i = 0; i < _staleDelegateKeys.Count; i++)
            _audioFileStates.Remove(_staleDelegateKeys[i]);
    }

    private static bool RequestsMatch(List<AudioStreamRequest> left, List<AudioStreamRequest> right)
    {
        if (left.Count != right.Count)
            return false;

        for (int i = 0; i < left.Count; i++)
        {
            AudioStreamRequest a = left[i];
            AudioStreamRequest b = right[i];
            if (!string.Equals(a.StreamKey, b.StreamKey, StringComparison.Ordinal)
                || a.Kind != b.Kind
                || !string.Equals(a.Target, b.Target, StringComparison.OrdinalIgnoreCase)
                || (a.ReadPlayback is not null) != (b.ReadPlayback is not null)
                || (a.ReadAudioFileOptions is not null) != (b.ReadAudioFileOptions is not null))
            {
                return false;
            }
        }

        return true;
    }

    private sealed class AudioFileOptionState
    {
        private volatile bool _play = true;
        private volatile bool _loop = true;
        private volatile float _volume = 1f;
        private volatile float _startSeconds;

        public void Update(AudioFileOptions options)
        {
            _play = options.Play;
            _loop = options.Loop;
            _volume = options.Volume;
            _startSeconds = options.StartSeconds;
        }

        public AudioFileOptions Snapshot() => new(_play, _loop, _volume, _startSeconds);
    }

    private static string? ReadTargetAsset(SceneNode node)
        => node.Assets is not null
           && node.Assets.TryGetValue(AudioStreamKey.TargetAssetKey, out string? value)
           && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;
}
