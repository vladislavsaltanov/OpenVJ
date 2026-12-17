using OpenVJ.Platform.Contract;

namespace OpenVJ.Platform.Win.Encode;

/// <summary>
/// Pure ffmpeg argument construction for the record backend: raw NV12 frames arrive on stdin and live PCM
/// audio on a named pipe, muxed directly into the final container in one ffmpeg process (no intermediate
/// Matroska/WAV, no post-take transcode). <see cref="BuildMuxArgs"/> remains for recovering legacy temp takes.
/// Split out so the mapping is unit-testable without a GPU.
/// </summary>
internal static class FfmpegCommandBuilder
{
    /// <summary>
    /// [Query] Arguments for the live encode: stdin NV12 (+ optional named-pipe PCM audio) → the final
    /// <paramref name="outputPath"/> container, written directly.
    /// </summary>
    public static string[] BuildVideoArgs(
        FfmpegVideoOptions options, int width, int height, int fps, string outputPath,
        AudioTrackOptions? audio = null, string? audioPipePath = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (audio is not null && string.IsNullOrWhiteSpace(audioPipePath))
            throw new ArgumentException("An audio track needs a live PCM pipe path.", nameof(audioPipePath));

        // Live capture is capped with a generous queue because frames arrive steadily. Offline render runs as
        // fast as the encoder accepts, so a huge queue just buffers raw NV12 (3 MB/frame) ahead of back-pressure.
        string queueSize = options.Offline ? "16" : "512";
        List<string> args = new()
        {
            "-hide_banner", "-loglevel", "warning",
            "-y",
            "-thread_queue_size", queueSize,
            "-f", "rawvideo",
            "-pixel_format", "nv12",
            "-video_size", $"{width}x{height}",
        };

        // Live: stamp by arrival wall clock. Without it the rawvideo demuxer defaults tbr to 25 and ffmpeg
        // silently drops most frames onto that grid (measured), and CFR by frame index turns every missed
        // render slot into permanent A/V drift (measured 0.59 s over a 28 s take). With wall-clock stamps,
        // -vsync cfr fills gaps by duplicating the last frame on the fixed-rate grid so the file duration
        // stays real time; VFR keeps the gaps as variable frame times.
        // Offline: frames are fed faster than real time from a deterministic pass, so the demuxer must stamp
        // by input frame index against the encoder fps instead of arrival wall clock.
        if (options.Offline)
            args.AddRange(["-framerate", fps.ToString(), "-i", "pipe:0"]);
        else
            args.AddRange(["-framerate", fps.ToString(), "-use_wallclock_as_timestamps", "1", "-i", "pipe:0"]);

        if (audio is { } audioFormat)
        {
            string pcmFormat = audioFormat.BitsPerSample == 32 ? "f32le" : "s16le";
            args.AddRange([
                "-thread_queue_size", queueSize,
                "-f", pcmFormat,
                "-ar", audioFormat.SampleRate.ToString(),
                "-ac", audioFormat.Channels.ToString(),
                "-i", audioPipePath!,
            ]);
        }

        if (audio is null)
            args.AddRange(["-map", "0:v:0", "-an"]);
        else
            args.AddRange(["-map", "0:v:0", "-map", "1:a:0"]);

        args.AddRange(["-c:v", options.VideoCodec]);

        string codec = options.VideoCodec.ToLowerInvariant();
        bool bitrateMode = string.Equals(options.QualityMode, "bitrate", StringComparison.OrdinalIgnoreCase);
        if (codec.Contains("amf"))
        {
            if (bitrateMode)
            {
                args.AddRange(["-rc", string.Equals(options.RateControl, "cbr", StringComparison.OrdinalIgnoreCase) ? "cbr" : "vbr"]);
                args.AddRange(["-b:v", $"{options.BitrateKbps}k"]);
            }
            else
            {
                int qp = Math.Clamp(options.Crf, 0, 51);
                args.AddRange(["-rc", "cqp", "-qp_i", qp.ToString(), "-qp_p", qp.ToString()]);
            }

            if (!string.IsNullOrWhiteSpace(options.Preset))
                args.AddRange(["-quality", options.Preset]);
        }
        else if (codec.Contains("nvenc"))
        {
            if (bitrateMode)
            {
                args.AddRange(["-b:v", $"{options.BitrateKbps}k"]);
                if (string.Equals(options.RateControl, "cbr", StringComparison.OrdinalIgnoreCase))
                    args.AddRange(["-maxrate", $"{options.BitrateKbps}k", "-bufsize", $"{options.BitrateKbps * 2}k"]);
            }
            else
            {
                // NVENC's -cq is a VBR target that saturates and softens fine detail well before the requested
                // level (measured: cq 5 and cq 12 produce byte-identical soft encodes). Constant QP delivers the
                // requested quality; the range is 0..51.
                args.AddRange(["-rc", "constqp", "-qp", Math.Clamp(options.Crf, 0, 51).ToString()]);
            }

            if (!string.IsNullOrWhiteSpace(options.Preset))
                args.AddRange(["-preset", options.Preset]);
        }
        else if (codec.Contains("qsv"))
        {
            if (bitrateMode)
                args.AddRange(["-b:v", $"{options.BitrateKbps}k"]);
            else
                args.AddRange(["-global_quality", Math.Clamp(options.Crf, 1, 51).ToString()]);

            if (!string.IsNullOrWhiteSpace(options.Preset))
                args.AddRange(["-preset", options.Preset]);
        }
        else
        {
            if (bitrateMode)
            {
                args.AddRange(["-b:v", $"{options.BitrateKbps}k"]);
                if (string.Equals(options.RateControl, "cbr", StringComparison.OrdinalIgnoreCase))
                    args.AddRange(["-maxrate", $"{options.BitrateKbps}k", "-bufsize", $"{options.BitrateKbps * 2}k"]);
            }
            else
            {
                args.AddRange(["-crf", options.Crf.ToString()]);
                if (codec.Contains("vpx"))
                    args.AddRange(["-b:v", "0"]);
            }

            if (!string.IsNullOrWhiteSpace(options.Preset))
                args.AddRange(["-preset", options.Preset]);
        }

        if (!string.IsNullOrWhiteSpace(options.Profile))
        {
            args.AddRange(["-profile:v", options.Profile]);
        }
        else if (codec.Contains("h264", StringComparison.OrdinalIgnoreCase) || codec.StartsWith("libx264", StringComparison.OrdinalIgnoreCase))
        {
            // ffmpeg's h264_nvenc default is Main; High adds 8x8 transforms and better quality per bit.
            args.AddRange(["-profile:v", "high"]);
        }

        // Cap the H.264 level at the first level admitting this geometry/rate (same Annex A table as the
        // MF writer): an unconstrained 4K60 auto-level can exceed what Apple players accept (High@5.2).
        // Bitrate term is 0 here (const-QP has no target); level 999 = no table level admits it, so omit.
        if (codec.Contains("h264", StringComparison.OrdinalIgnoreCase) || codec.StartsWith("libx264", StringComparison.OrdinalIgnoreCase))
        {
            int requiredLevel = MfH264SinkWriter.RequiredH264Level(width, height, fps, 0);
            if (requiredLevel <= 52)
                args.AddRange(["-level:v", $"{requiredLevel / 10}.{requiredLevel % 10}"]);
        }

        // The converter emits limited-range BT.709 (D3D11Nv12SurfacePool); tag it so players do not
        // decode HD as the wrong matrix or range.
        args.AddRange(["-color_primaries", "bt709", "-color_trc", "bt709", "-colorspace", "bt709", "-color_range", "tv"]);

        // Hardware encoders take NV12 directly; forcing yuv420p only invites a CPU scaler in between.
        bool hardwareEncoder = codec.Contains("nvenc") || codec.Contains("amf") || codec.Contains("qsv");
        if (!string.IsNullOrWhiteSpace(options.PixelFormat)
            && !(hardwareEncoder && string.Equals(options.PixelFormat, "yuv420p", StringComparison.OrdinalIgnoreCase)))
        {
            args.AddRange(["-pix_fmt", options.PixelFormat]);
        }
        // Explicit output sync: left automatic, ffmpeg estimates tbr from the first arrivals and
        // silently drops most frames to match it (measured: 595 of 3598 frames kept).
        if (string.Equals(options.FrameTiming, "cfr", StringComparison.OrdinalIgnoreCase))
            args.AddRange(["-vsync", "cfr", "-r", fps.ToString()]);
        else
            args.AddRange(["-vsync", "vfr"]);

        if (audio is not null)
        {
            args.AddRange(["-c:a", options.AudioCodec]);
            if (!string.Equals(options.AudioCodec, "pcm_s16le", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(options.AudioCodec, "flac", StringComparison.OrdinalIgnoreCase))
            {
                args.AddRange(["-b:a", $"{options.AudioBitrateKbps}k"]);
            }

            if (options.AudioSampleRate > 0)
                args.AddRange(["-ar", options.AudioSampleRate.ToString()]);
            if (options.AudioChannels > 0)
                args.AddRange(["-ac", options.AudioChannels.ToString()]);
        }

        // Apple QuickTime/Safari/Finder reject HEVC MP4/MOV with the default 'hev1' sample entry; the hvc1
        // tag (and +faststart below) makes hardware/software HEVC files play without re-encoding to libx264.
        string extension = Path.GetExtension(outputPath).TrimStart('.').ToLowerInvariant();
        if (IsHevcCodec(codec) && extension is "mp4" or "mov")
            args.AddRange(["-tag:v", "hvc1"]);

        args.AddRange(SplitExtra(options.ExtraArgs));
        if (extension is "mp4" or "mov")
        {
            if (options.Offline)
                args.AddRange(["-movflags", "+faststart"]);
            else
            {
                // Live takes: fragmented hybrid MP4 bounds a crash/kill to the last ~2 s fragment instead of
                // losing the whole take to a missing final moov (kill-verified on ffmpeg 8.1: a mid-take kill
                // leaves a playable file; clean stop restores the regular MP4 layout). A 2 s GOP caps the
                // fragment window. Never combine with +faststart (measured muxer A/V desync).
                args.AddRange(["-g", (fps * 2).ToString(), "-movflags", "frag_keyframe+empty_moov+hybrid_fragmented", "-frag_duration", "2000000"]);
            }
        }
        args.Add(outputPath);
        return [.. args];
    }

    /// <summary>
    /// [Query] Arguments for the final mux: video copy from the intermediate, audio transcoded from WAV.
    /// <paramref name="audioInputRateHz"/> &gt; 0 reinterprets the WAV at the measured device rate
    /// (clock-skew compensation) and resamples the output back to the nominal captured rate.
    /// </summary>
    public static string[] BuildMuxArgs(
        FfmpegVideoOptions options, string tempVideoPath, string? tempAudioWavPath, string finalPath,
        int audioInputRateHz = 0, int nominalRateHz = 0)
    {
        ArgumentNullException.ThrowIfNull(options);
        List<string> args =
        [
            "-hide_banner", "-loglevel", "warning",
            "-y",
            "-i", tempVideoPath,
        ];
        if (!string.IsNullOrEmpty(tempAudioWavPath))
        {
            if (audioInputRateHz > 0)
                args.AddRange(["-ar", audioInputRateHz.ToString()]);
            args.AddRange(["-i", tempAudioWavPath]);
        }

        args.AddRange(["-map", "0:v:0"]);
        if (!string.IsNullOrEmpty(tempAudioWavPath))
        {
            args.AddRange(["-map", "1:a:0", "-c:a", options.AudioCodec]);
            if (!string.Equals(options.AudioCodec, "pcm_s16le", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(options.AudioCodec, "flac", StringComparison.OrdinalIgnoreCase))
            {
                args.AddRange(["-b:a", $"{options.AudioBitrateKbps}k"]);
            }

            if (options.AudioSampleRate > 0)
                args.AddRange(["-ar", options.AudioSampleRate.ToString()]);
            else if (audioInputRateHz > 0 && nominalRateHz > 0)
                args.AddRange(["-ar", nominalRateHz.ToString()]);
            if (options.AudioChannels > 0)
                args.AddRange(["-ac", options.AudioChannels.ToString()]);
        }

        args.AddRange(["-c:v", "copy"]);

        string extension = Path.GetExtension(finalPath).TrimStart('.').ToLowerInvariant();
        if (IsHevcCodec(options.VideoCodec.ToLowerInvariant()) && extension is "mp4" or "mov")
            args.AddRange(["-tag:v", "hvc1"]);
        if (extension is "mp4" or "mov")
            args.AddRange(["-movflags", "+faststart"]);

        args.Add(finalPath);
        return [.. args];
    }

    /// <summary>[Query] True for HEVC encoders (NVENC/AMF/QSV/libx265) whose MP4/MOV needs the Apple 'hvc1' tag.</summary>
    internal static bool IsHevcCodec(string codecLower)
        => codecLower.Contains("hevc", StringComparison.Ordinal)
            || codecLower.Contains("h265", StringComparison.Ordinal)
            || codecLower.Contains("x265", StringComparison.Ordinal);

    /// <summary>[Query] Splits free-form extra args on whitespace (no quote handling, by design).</summary>
    internal static string[] SplitExtra(string? extra)
        => string.IsNullOrWhiteSpace(extra)
            ? []
            : extra.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
}
