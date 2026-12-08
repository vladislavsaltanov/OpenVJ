namespace OpenVJ.Platform.Contract;

/// <summary>
/// Encoder choices for the ffmpeg record backend, resolved by the shell from app settings before
/// <see cref="IVideoEncoder.Start"/>: container, codec, quality mode, optional profile/pixel format
/// and extra pass-through arguments. Record size and frame rate travel through Start itself.
/// </summary>
public sealed record FfmpegVideoOptions
{
    /// <summary>Absolute path to the ffmpeg executable.</summary>
    public required string FfmpegPath { get; init; }

    /// <summary>Final container extension without dot: mp4, mkv or mov.</summary>
    public string Container { get; init; } = "mp4";

    /// <summary>ffmpeg video encoder name (h264_nvenc, hevc_nvenc, libx264, …), from the probed-working list.</summary>
    public string VideoCodec { get; init; } = "h264_nvenc";

    /// <summary>"crf" for CRF/CQ quality, "bitrate" for VBR/CBR target bitrate.</summary>
    public string QualityMode { get; init; } = "crf";

    /// <summary>CRF/CQ value when <see cref="QualityMode"/> is "crf".</summary>
    public int Crf { get; init; } = 18;

    /// <summary>Target video bitrate (kbps) when <see cref="QualityMode"/> is "bitrate".</summary>
    public int BitrateKbps { get; init; } = 12_000;

    /// <summary>"vbr" or "cbr" for bitrate mode.</summary>
    public string RateControl { get; init; } = "vbr";

    /// <summary>Encoder speed preset text ("p4", "medium", "veryfast", …); empty omits the argument.</summary>
    public string Preset { get; init; } = string.Empty;

    /// <summary>H.264/HEVC profile name ("high", "main", …); empty omits the argument.</summary>
    public string Profile { get; init; } = string.Empty;

    /// <summary>Output pixel format ("yuv420p" default); empty omits the argument.</summary>
    public string PixelFormat { get; init; } = "yuv420p";

    /// <summary>Audio codec for the mux step: aac, opus, flac or pcm_s16le.</summary>
    public string AudioCodec { get; init; } = "aac";

    /// <summary>Audio bitrate (kbps); ignored for pcm.</summary>
    public int AudioBitrateKbps { get; init; } = 192;

    /// <summary>Resample rate (Hz) for the mux step; 0 keeps the captured rate.</summary>
    public int AudioSampleRate { get; init; }

    /// <summary>Channel count for the mux step; 0 keeps the captured layout.</summary>
    public int AudioChannels { get; init; }

    /// <summary>Free-form extra ffmpeg arguments appended to the video encode command (space-split).</summary>
    public string ExtraArgs { get; init; } = string.Empty;

    /// <summary>"vfr" (wall-clock stamps, drops leave gaps) or "cfr" (constant-rate input, frames dup/drop to the rate).</summary>
    public string FrameTiming { get; init; } = "vfr";
}
