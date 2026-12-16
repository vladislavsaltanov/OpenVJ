using OpenVJ.Plugin.Contract;

namespace OpenVJ.Platform.Contract;

/// <summary>
/// Record seam: one take of hardware or CPU H.264 encoding, so the shell starts, feeds and stops a recording without
/// naming Media Foundation, Vortice or an encoder surface. The composite is drawn a second time into an encoder-owned
/// texture; the timestamp is the caller's (wall clock live, frame index offline).
/// </summary>
public interface IVideoEncoder : IDisposable
{
    /// <summary>True while a take is open and <see cref="Encode"/> accepts frames.</summary>
    bool IsRecording { get; }

    /// <summary>Samples the muxer accepted; stays readable after <see cref="Stop"/> for the take summary.</summary>
    long FramesWritten { get; }

    /// <summary>Frames a busy hardware encoder made the producer drop (newest wins); always 0 on the CPU path.</summary>
    long FramesDropped { get; }

    /// <summary>Encoded samples the muxer rejected.</summary>
    long WriteFailures { get; }

    /// <summary>The first per-frame failure, or null.</summary>
    string? FirstFailure { get; }

    /// <summary>Why finalization failed, or null when the MP4 index was written.</summary>
    string? FinalizeFailure { get; }

    /// <summary>Hardware encoder MFT in use or "CPU readback" on the fallback; null before <see cref="Start"/>.</summary>
    string? EncoderName { get; }

    /// <summary>How the hardware rate control was configured, or null on the CPU path.</summary>
    string? CodecConfiguration { get; }

    /// <summary>PCM chunks accepted for the AAC track; readable after <see cref="Stop"/> like <see cref="FramesWritten"/>.</summary>
    long AudioSamplesWritten { get; }

    /// <summary>Optional live pipeline timing summary (worker stages, frame/drop counts); null when unavailable.</summary>
    string? PipelineStats => null;

    /// <summary>
    /// Opens the take: encoder surface, hardware MFT or pinned-readback fallback. Throws when neither starts.
    /// <paramref name="audio"/> adds an AAC track in that format; null records video only.
    /// </summary>
    void Start(string path, int width, int height, int fps, AudioTrackOptions? audio = null);

    /// <summary>Draws <paramref name="composite"/> into the encoder surface and submits it at <paramref name="timestampHns"/>.</summary>
    void Encode(GpuTextureRef composite, long timestampHns);

    /// <summary>
    /// Submits one interleaved PCM block in the take's <see cref="Start"/> audio format at
    /// <paramref name="timestampHns"/>; the encoder derives the duration from the byte count.
    /// </summary>
    void EncodeAudio(ReadOnlySpan<byte> pcm, long timestampHns);

    /// <summary>Finalizes the MP4 and releases encoder-side resources; the counters stay readable.</summary>
    void Stop();

    /// <summary>
    /// Returns a one-shot cleanup action that disposes render-thread GPU resources (the drawable Skia target,
    /// encoder surface and shared 11on12 mutex views), or null if already taken/empty. Must run on the render
    /// thread (or after the render loop has stopped).
    /// </summary>
    Action? TakeRenderCleanup();
}
