namespace OpenVJ.Platform.Contract;

/// <summary>
/// Interleaved PCM layout shared by the loopback tap, file audio decoders and the muxer, so an audio track is
/// described without naming a platform media type.
/// </summary>
public readonly record struct AudioTrackOptions(int SampleRate, int Channels, int BitsPerSample)
{
    /// <summary>The one track the record path opens today: 48 kHz stereo 16-bit.</summary>
    public static AudioTrackOptions Default => new(48_000, 2, 16);

    /// <summary>Bytes in one interleaved frame.</summary>
    public int BlockAlign => Channels * (BitsPerSample / 8);

    /// <summary>Nominal byte rate of the PCM stream.</summary>
    public int AverageBytesPerSecond => SampleRate * BlockAlign;
}
