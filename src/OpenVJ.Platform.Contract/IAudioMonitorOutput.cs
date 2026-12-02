namespace OpenVJ.Platform.Contract;

/// <summary>
/// Real-time OS speaker output engine draining mixed 48 kHz stereo float32 frames from an
/// <see cref="OpenVJ.Audio.AudioOutputMixer"/>. Degrades gracefully when no render endpoint exists or swaps.
/// </summary>
public interface IAudioMonitorOutput : IDisposable
{
    /// <summary>[Query] True while an active hardware render stream is playing.</summary>
    bool IsRunning { get; }

    /// <summary>[Command] Starts background playback.</summary>
    void Start();

    /// <summary>[Command] Stops playback and joins the render thread cleanly.</summary>
    void Stop();
}
