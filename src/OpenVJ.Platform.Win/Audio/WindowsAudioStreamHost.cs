using OpenVJ.Audio;
using OpenVJ.Platform.Contract;
using OpenVJ.Platform.Win.Decode;

namespace OpenVJ.Platform.Win.Audio;

/// <summary>
/// Reconciles active Windows audio analysis streams (device loopback, capture devices, per-process loopback,
/// and live video-file audio tracks) against a shared <see cref="AudioStreamRegistry"/>, cleanly disposing
/// obsolete or removed streams when scenes change, decks sleep, or nodes are deleted.
/// </summary>
public sealed class WindowsAudioStreamHost : IAudioStreamHost
{
    private readonly AudioStreamRegistry _registry;
    private readonly AudioOutputMixer? _outputMixer;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, ManagedStream> _active = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private bool _disposed;

    public WindowsAudioStreamHost(AudioStreamRegistry registry, TimeProvider? time = null,
        AudioOutputMixer? outputMixer = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _time = time ?? TimeProvider.System;
        _outputMixer = outputMixer;
    }

    public IAudioCaptureCatalog Catalog { get; } = new WindowsAudioCaptureCatalog();

    /// <summary>
    /// [Command] Reconciles running streams with <paramref name="requests"/>, starting newly needed streams and
    /// stopping/removing stale ones while leaving unchanged streams undisturbed.
    /// </summary>
    public void SyncStreams(IReadOnlyCollection<AudioStreamRequest> requests)
    {
        ArgumentNullException.ThrowIfNull(requests);

        List<ManagedStream> toDispose = [];
        lock (_gate)
        {
            if (_disposed)
                return;

            Dictionary<string, AudioStreamRequest> desired = new(requests.Count, StringComparer.Ordinal);
            foreach (AudioStreamRequest request in requests)
                desired[request.StreamKey] = request;

            List<string> staleKeys = [];
            foreach ((string key, ManagedStream existing) in _active)
            {
                if (!desired.TryGetValue(key, out AudioStreamRequest? next) || !Matches(existing.Request, next))
                    staleKeys.Add(key);
            }

            foreach (string key in staleKeys)
            {
                if (_active.Remove(key, out ManagedStream? removed))
                    toDispose.Add(removed);
                _registry.Remove(key);
            }

            foreach ((string key, AudioStreamRequest request) in desired)
            {
                if (_active.ContainsKey(key))
                    continue;

                SpectrumAnalyzer analyzer = _registry.GetOrAdd(key, static () => new SpectrumAnalyzer());
                ManagedStream? created = StartStream(request, analyzer, _time, _outputMixer);
                if (created is not null)
                    _active[key] = created;
                else
                    _registry.Remove(key);
            }
        }

        // Stop threads/COM outside the gate so SyncStreams never holds the lock while joining up to 2 s.
        foreach (ManagedStream stale in toDispose)
            stale.Dispose();
    }

    /// <summary>[Query] Concise status message for an active stream key; empty when healthy or absent.</summary>
    public string DescribeStatus(string streamKey)
    {
        if (string.IsNullOrEmpty(streamKey))
            return string.Empty;

        lock (_gate)
        {
            return _active.TryGetValue(streamKey, out ManagedStream? stream)
                ? stream.ReadStatus()
                : string.Empty;
        }
    }

    /// <summary>[Query] Transport snapshot for a live <c>ctrl.audio_file</c> stream.</summary>
    public bool TryGetAudioFileState(string streamKey, out AudioFileState state)
    {
        if (string.IsNullOrEmpty(streamKey))
        {
            state = default;
            return false;
        }

        lock (_gate)
        {
            if (!_disposed && _active.TryGetValue(streamKey, out ManagedStream? stream)
                && stream.Inner is LiveAudioFileAnalyzer analyzer)
                return analyzer.TryGetState(out state);
        }

        state = default;
        return false;
    }

    public void Dispose()
    {
        List<ManagedStream> all;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            all = new List<ManagedStream>(_active.Values);
            _active.Clear();
            _registry.Clear();
        }

        foreach (ManagedStream stream in all)
            stream.Dispose();
    }

    private static bool Matches(AudioStreamRequest a, AudioStreamRequest b)
        => a.Kind == b.Kind
           && string.Equals(a.Target, b.Target, StringComparison.OrdinalIgnoreCase)
           && (a.ReadPlayback is not null) == (b.ReadPlayback is not null)
           && (a.ReadAudioFileOptions is not null) == (b.ReadAudioFileOptions is not null);

    private static ManagedStream? StartStream(
        AudioStreamRequest request, SpectrumAnalyzer analyzer, TimeProvider time, AudioOutputMixer? outputMixer)
    {
        switch (request.Kind)
        {
            case AudioStreamKind.SystemLoopback:
            {
                var source = new WasapiLoopbackSource(analyzer, time, request.Target, isCapture: false,
                    outputMixer, request.StreamKey);
                source.Start();
                return new ManagedStream(request, () => source.Status, source);
            }

            case AudioStreamKind.CaptureDevice:
            {
                var source = new WasapiLoopbackSource(analyzer, time, request.Target, isCapture: true,
                    outputMixer, request.StreamKey);
                source.Start();
                return new ManagedStream(request, () => source.Status, source);
            }

            case AudioStreamKind.ProcessLoopback:
            {
                if (string.IsNullOrWhiteSpace(request.Target))
                    return null;

                var source = new WasapiProcessLoopbackSource(analyzer, request.Target, time,
                    outputMixer, request.StreamKey);
                source.Start();
                return new ManagedStream(request, () => source.Status, source);
            }

            case AudioStreamKind.VideoFile:
            {
                if (string.IsNullOrWhiteSpace(request.Target) || request.ReadPlayback is null)
                    return null;

                var source = new LiveVideoAudioAnalyzer(request.Target, analyzer, request.ReadPlayback, time,
                    outputMixer, request.StreamKey);
                source.Start();
                return new ManagedStream(request, () => source.Status, source);
            }

            case AudioStreamKind.AudioFile:
            {
                if (string.IsNullOrWhiteSpace(request.Target) || request.ReadAudioFileOptions is null)
                    return null;

                var source = new LiveAudioFileAnalyzer(request.Target, analyzer, request.ReadAudioFileOptions, time,
                    outputMixer, request.StreamKey);
                source.Start();
                return new ManagedStream(request, () => source.Status, source);
            }

            default:
                return null;
        }
    }

    private sealed class ManagedStream(AudioStreamRequest request, Func<string> readStatus, IDisposable inner) : IDisposable
    {
        public AudioStreamRequest Request { get; } = request;
        public Func<string> ReadStatus { get; } = readStatus;
        public IDisposable Inner { get; } = inner;
        public void Dispose() => Inner.Dispose();
    }
}
