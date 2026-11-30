namespace OpenVJ.Platform.Contract;

/// <summary>
/// Offline audio seam: decoded PCM blocks from a file's own audio track, so the render pass feeds the encoder
/// without naming Media Foundation. The rig returns null for a file with no decodable track, never an exception.
/// </summary>
public interface IAudioFileSource : IDisposable
{
    /// <summary>PCM layout of every block <see cref="TryRead"/> returns.</summary>
    AudioTrackOptions Format { get; }

    /// <summary>Next decoded PCM block and its presentation time; false at end of stream.</summary>
    bool TryRead(out ReadOnlyMemory<byte> pcm, out long timestampHns);
}
