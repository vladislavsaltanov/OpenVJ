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

    /// <summary>Starts capture in the background; an unavailable endpoint does not throw.</summary>
    void Start();
}
