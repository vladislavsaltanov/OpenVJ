namespace OpenVJ.Platform.Contract;

/// <summary>
/// Audio-capture seam: the loopback analyzer feed behind the modulation path, so the shell names no WASAPI type.
/// Degrade, never fail: a missing endpoint or a dead audio service leaves <see cref="IsRunning"/> false and the show
/// keeps running with silent bands.
/// </summary>
public interface IAudioCapture : IDisposable
{
    /// <summary>True while the capture thread holds a started client.</summary>
    bool IsRunning { get; }

    /// <summary>PCM format of <see cref="ReadPcm"/> while capture runs; null before the client starts and after it stops.</summary>
    AudioTrackOptions? Format { get; }

    /// <summary>Copies buffered loopback PCM into <paramref name="destination"/>; bytes copied, 0 when empty.</summary>
    int ReadPcm(Span<byte> destination);

    /// <summary>Discards buffered PCM so a new take starts at the current wall clock.</summary>
    void ResetPcm();

    /// <summary>Starts capture in the background; an unavailable endpoint does not throw.</summary>
    void Start();
}
