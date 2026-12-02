namespace OpenVJ.Platform.Contract;

/// <summary>
/// Playback controls of a file source a platform decoder returns; a decoder that cannot seek simply does not
/// implement it, and the shell's file controls degrade to no-ops.
/// </summary>
public interface IMediaPlayback
{
    /// <summary>True while the decoder is paused; it keeps its last frame on the graph.</summary>
    bool IsPaused { get; }

    /// <summary>Current play position in seconds from the start of the file.</summary>
    double PositionSeconds { get; }

    /// <summary>Total duration in seconds; 0 while the decoder has not read the header yet.</summary>
    double DurationSeconds { get; }

    /// <summary>Pauses or resumes decoding without freezing the render loop.</summary>
    void SetPaused(bool paused);

    /// <summary>Seeks to <paramref name="seconds"/> from the start of the file.</summary>
    void SeekSeconds(double seconds);
}
