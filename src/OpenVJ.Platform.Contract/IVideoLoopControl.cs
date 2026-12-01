namespace OpenVJ.Platform.Contract;

/// <summary>
/// Optional playback-mode control implemented by looping video file sources (used by <c>gen.video_loop</c>).
/// Separate from <see cref="IMediaPlayback"/> because clip import pauses/seeks while generator nodes drive speed and loop.
/// </summary>
public interface IVideoLoopControl
{
    /// <summary>[Command] Sets whether reaching EOS rewinds to frame 0 or holds on the last decoded frame.</summary>
    void SetLoop(bool loop);

    /// <summary>[Command] Scales playback rate relative to file FPS (0 pauses advancement cleanly).</summary>
    void SetPlaybackSpeed(float speed);
}
