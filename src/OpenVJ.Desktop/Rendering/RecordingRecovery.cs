namespace OpenVJ.Desktop.Rendering;

/// <summary>One crashed take awaiting mux: intermediate Matroska, optional WAV sidecar, final path.</summary>
public sealed record RecordingRecoveryCandidate(string TempVideoPath, string? TempAudioPath, string FinalPath);

/// <summary>
/// Finds ffmpeg-backend intermediates left behind by a crash (a `.video.mkv` without its final file
/// being produced from it) so the shell can offer a mux instead of losing the take.
/// </summary>
public static class RecordingRecovery
{
    public const string VideoSuffix = ".video.mkv";
    public const string AudioSuffix = ".audio.wav";

    /// <summary>[Query] All recoverable takes in <paramref name="folder"/> (empty when the folder is missing).</summary>
    public static IReadOnlyList<RecordingRecoveryCandidate> Scan(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return [];

        List<RecordingRecoveryCandidate> candidates = [];
        foreach (string tempVideo in Directory.EnumerateFiles(folder, "*" + VideoSuffix))
        {
            if (new FileInfo(tempVideo).Length == 0)
                continue; // a take that died before its first frame cannot be muxed
            string finalPath = tempVideo[..^VideoSuffix.Length];
            string audioPath = finalPath + AudioSuffix;
            candidates.Add(new RecordingRecoveryCandidate(
                tempVideo, File.Exists(audioPath) ? audioPath : null, finalPath));
        }

        candidates.Sort((a, b) => string.Compare(a.TempVideoPath, b.TempVideoPath, StringComparison.Ordinal));
        return candidates;
    }
}
