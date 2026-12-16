using OpenVJ.Audio;

namespace OpenVJ.Platform.Contract;

/// <summary>Audio backend category backing a named stream in <see cref="IAudioStreamHost"/>.</summary>
public enum AudioStreamKind
{
    SystemLoopback,
    CaptureDevice,
    ProcessLoopback,
    VideoFile,
    AudioFile,
}

/// <summary>Active Windows/macOS render or capture endpoint presented to the user in node pickers.</summary>
public sealed record AudioEndpointInfo(string Id, string Name, bool IsCapture, bool IsDefault);

/// <summary>Running OS process eligible for per-process audio loopback capture.</summary>
public sealed record AudioProcessInfo(string ProcessName, string DisplayTitle, int ProcessId);

/// <summary>Live playback clock snapshot from a video source so its audio analyzer stays frame-locked.</summary>
public readonly record struct AudioPlaybackState(double PositionSeconds, bool IsPaused, bool HasVideo, float Speed = 1f);

/// <summary>Snapshot of one standalone audio-file stream for the inspector transport controls.</summary>
public readonly record struct AudioFileState(double PositionSeconds, double DurationSeconds, bool IsPlaying);

/// <summary>Live transport controls for a standalone audio-file import node; read lock-free on each decode poll.</summary>
public readonly record struct AudioFileOptions(bool Play, bool Loop, float Volume, float StartSeconds)
{
    public static AudioFileOptions Default => new(true, true, 1f, 0f);
}

/// <summary>Declarative request for one active stream managed by <see cref="IAudioStreamHost"/>.</summary>
public sealed record AudioStreamRequest(
    string StreamKey,
    AudioStreamKind Kind,
    string? Target,
    Func<AudioPlaybackState>? ReadPlayback = null,
    Func<AudioFileOptions>? ReadAudioFileOptions = null);

/// <summary>Platform discovery seam for OS audio endpoints (render loopback / mic) and running processes.</summary>
public interface IAudioCaptureCatalog
{
    /// <summary>[Query] Active audio endpoints (<paramref name="capture"/> true = microphones/cam inputs, false = render outputs).</summary>
    IReadOnlyList<AudioEndpointInfo> EnumerateEndpoints(bool capture);

    /// <summary>[Query] Running processes available for per-process audio loopback capture.</summary>
    IReadOnlyList<AudioProcessInfo> EnumerateProcesses();
}

/// <summary>
/// Manages per-stream <see cref="SpectrumAnalyzer"/> producers (OS loopback devices, capture devices, per-process
/// loopback, and live video-file audio analysis) and cleans up unused native clients on graph changes.
/// </summary>
public interface IAudioStreamHost : IDisposable
{
    /// <summary>[Query] Live discovery catalog for OS endpoints and running processes.</summary>
    IAudioCaptureCatalog Catalog { get; }

    /// <summary>[Command] Starts missing streams and stops/disposes streams absent from <paramref name="requests"/>.</summary>
    void SyncStreams(IReadOnlyCollection<AudioStreamRequest> requests);

    /// <summary>[Query] Human-readable stream state for inspector feedback, or null when unknown.</summary>
    string? DescribeStatus(string streamKey);

    /// <summary>[Query] Transport snapshot of a live audio-file stream (position, duration, playing), or false when absent.</summary>
    bool TryGetAudioFileState(string streamKey, out AudioFileState state)
    {
        state = default;
        return false;
    }
}
