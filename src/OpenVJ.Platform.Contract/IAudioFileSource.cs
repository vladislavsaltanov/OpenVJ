namespace OpenVJ.Platform.Contract;

/// <summary>PCM layout of every block <see cref="TryRead"/> returns.</summary>
public interface IAudioFileSource : IDisposable
{
    /// <summary>PCM layout of every block <see cref="TryRead"/> returns.</summary>
    AudioTrackOptions Format { get; }

    /// <summary>Track duration in seconds from the container presentation attributes, or 0 when unknown.</summary>
    double DurationSeconds { get; }


    /// <summary>Next decoded PCM block and its presentation time; false at end of stream.</summary>
    bool TryRead(out ReadOnlyMemory<byte> pcm, out long timestampHns);
}
