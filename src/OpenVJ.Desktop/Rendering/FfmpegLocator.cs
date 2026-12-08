using System.Diagnostics;

namespace OpenVJ.Desktop.Rendering;

/// <summary>Result of probing one ffmpeg executable: version banner and the candidate encoders that actually encoded.</summary>
public sealed record FfmpegProbeResult(string Path, string Version, string[] WorkingCodecs);

/// <summary>
/// Locates ffmpeg (settings override, then PATH, then the common `C:\FFmpeg\bin` install) and probes
/// which candidate encoders really work on this machine by encoding a few lavfi frames with each.
/// Probing is the only source of the codec list — a name in `-encoders` is not proof it runs here.
/// </summary>
public static class FfmpegLocator
{
    /// <summary>Candidate encoders tried by the probe, fastest hardware first.</summary>
    public static readonly string[] CandidateCodecs =
    [
        "h264_nvenc", "hevc_nvenc", "av1_nvenc",
        "h264_amf", "hevc_amf", "av1_amf",
        "h264_qsv", "hevc_qsv",
        "libx264", "libx265", "libvpx-vp9", "libsvtav1",
    ];

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Oldest supported ffmpeg major version (wall-clock pipe timestamps and current NVENC need it).</summary>
    public const int MinMajorVersion = 6;

    private static readonly Dictionary<string, string> VersionCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object VersionGate = new();

    /// <summary>[Query] First-line version banner for <paramref name="path"/> (cached), or null when it cannot run.</summary>
    public static string? GetVersion(string path)
    {
        lock (VersionGate)
        {
            if (VersionCache.TryGetValue(path, out string? cached))
                return cached;
        }

        string? version = null;
        try
        {
            (int exitCode, string stdout, string stderr) = RunProcessAsync(path, ["-hide_banner", "-version"], CancellationToken.None)
                .GetAwaiter().GetResult();
            if (exitCode == 0)
            {
                version = (stdout.Length > 0 ? stdout : stderr)
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .FirstOrDefault();
            }
        }
        catch
        {
            version = null;
        }

        lock (VersionGate)
            VersionCache[path] = version ?? string.Empty;
        return version;
    }

    /// <summary>[Query] Major version parsed from a version banner ("ffmpeg version 7.1.1-…" → 7), or -1 when unknown.</summary>
    public static int ParseMajorVersion(string? versionBanner)
    {
        if (string.IsNullOrWhiteSpace(versionBanner))
            return -1;

        const string marker = "ffmpeg version ";
        int at = versionBanner.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
            return -1;

        string rest = versionBanner[(at + marker.Length)..].TrimStart();
        int dot = rest.IndexOfAny(['.', '-', ' ']);
        string major = dot >= 0 ? rest[..dot] : rest;
        return int.TryParse(major, out int value) ? value : -1;
    }

    /// <summary>[Query] Resolves the ffmpeg executable: existing override path, then PATH, then C:\FFmpeg\bin.</summary>
    public static string? ResolvePath(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
            return overridePath;

        string? pathEnvironment = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnvironment))
        {
            foreach (string directory in pathEnvironment.Split(Path.PathSeparator))
            {
                if (directory.Length == 0)
                    continue;
                string candidate = Path.Combine(directory, "ffmpeg.exe");
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        const string commonInstall = @"C:\FFmpeg\bin\ffmpeg.exe";
        return File.Exists(commonInstall) ? commonInstall : null;
    }

    /// <summary>[Command] Runs version + one tiny encode per candidate codec (bounded, killed on timeout).</summary>
    public static async Task<FfmpegProbeResult> ProbeAsync(string ffmpegPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ffmpegPath);
        string version = await RunCaptureAsync(ffmpegPath, ["-hide_banner", "-version"], cancellationToken)
            .ConfigureAwait(false);
        string versionLine = version.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? "ffmpeg";

        List<string> working = [];
        foreach (string codec in CandidateCodecs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string[] args =
            [
                "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "color=c=black:s=320x180:r=30",
                "-frames:v", "5",
                "-c:v", codec,
                "-f", "null", "-",
            ];
            (int exitCode, _, _) = await RunProcessAsync(ffmpegPath, args, cancellationToken).ConfigureAwait(false);
            if (exitCode == 0)
                working.Add(codec);
        }

        return new FfmpegProbeResult(ffmpegPath, versionLine, [.. working]);
    }

    private static async Task<string> RunCaptureAsync(string path, string[] args, CancellationToken cancellationToken)
    {
        (int exitCode, string stdout, string stderr) = await RunProcessAsync(path, args, cancellationToken).ConfigureAwait(false);
        return exitCode == 0 && stdout.Length > 0 ? stdout : stderr;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
        string path, string[] args, CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = new(path)
        {
            UseShellExecute = false,
            RedirectStandardInput = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string arg in args)
            startInfo.ArgumentList.Add(arg);

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"ffmpeg could not be started: {path}");
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ProbeTimeout);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Already exited.
            }

            throw;
        }

        return (process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }
}
