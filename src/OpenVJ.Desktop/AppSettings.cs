using System.Text.Json;
using OpenVJ.Platform.Contract;

namespace OpenVJ.Desktop;

/// <summary>Machine-level app settings persisted next to the SMPL models (%LocalAppData%/OpenVJ/settings.json).</summary>
public sealed class AppSettings
{
    /// <summary>Saved render-adapter preference, or null for Auto (first hardware adapter).</summary>
    public RenderAdapterIdentity? RenderAdapter { get; set; }

    /// <summary>Present without vsync (tearing) when the platform supports it; the FPS pacer owns the rate.</summary>
    public bool RenderTearing { get; set; }

    /// <summary>ffmpeg record-backend choices (used only when <see cref="FfmpegSettings.Backend"/> selects ffmpeg).</summary>
    public FfmpegSettings Ffmpeg { get; set; } = new();

    /// <summary>Project autosave interval in minutes; 0 disables autosave. Default 5.</summary>
    public int AutosaveMinutes { get; set; } = 5;

    /// <summary>Autosave target: "separate" (sibling .autosave file), "project" (the project file itself) or
    /// "appdata" (single file under %LocalAppData%/OpenVJ). Unknown values degrade to "separate".</summary>
    public string AutosaveMode { get; set; } = "separate";

    /// <summary>
    /// Preview sacrifice during recording: present the preview/monitor only every 4th frame so Present/vsync
    /// work leaves GPU headroom for the full-res graph and encoder. The recorded file is unaffected.
    /// </summary>
    public bool ThrottlePreviewOnRecord { get; set; }
}

/// <summary>ffmpeg backend choices as edited in Settings; built-in Media Foundation recording stays the default.</summary>
public sealed class FfmpegSettings
{
    /// <summary>"builtin" (Media Foundation) or "ffmpeg".</summary>
    public string Backend { get; set; } = "builtin";

    /// <summary>Explicit ffmpeg executable path; null searches PATH.</summary>
    public string? PathOverride { get; set; }

    /// <summary>Folder recordings are written into (timestamped names); empty = the user's Videos folder.</summary>
    public string RecordDirectory { get; set; } = string.Empty;

    /// <summary>Final container: mp4, mkv or mov.</summary>
    public string Container { get; set; } = "mp4";

    /// <summary>Video encoder name from the probed-working list.</summary>
    public string VideoCodec { get; set; } = "h264_nvenc";

    /// <summary>"crf" or "bitrate". "crf" is constant QP for NVENC (constqp) and CQP/CQ for AMF/QSV.</summary>
    public string QualityMode { get; set; } = "crf";

    /// <summary>CRF/CQ/QP value (0–51, lower = better; NVENC maps it to constant QP).</summary>
    public int Crf { get; set; } = 18;

    /// <summary>"vbr" or "cbr" (bitrate mode).</summary>
    public string RateControl { get; set; } = "vbr";

    public int BitrateKbps { get; set; } = 12_000;

    /// <summary>Speed preset text passed to the encoder; empty omits it.</summary>
    public string Preset { get; set; } = string.Empty;

    /// <summary>Profile name; empty lets ffmpeg choose.</summary>
    public string Profile { get; set; } = string.Empty;

    /// <summary>Output pixel format; default yuv420p.</summary>
    public string PixelFormat { get; set; } = "yuv420p";

    /// <summary>Record width; 0 = same as graph output (cropped to even).</summary>
    public int RecordWidth { get; set; }

    /// <summary>Record height; 0 = same as graph output (cropped to even).</summary>
    public int RecordHeight { get; set; }

    /// <summary>Record frame rate; 0 = output frame rate.</summary>
    public int RecordFps { get; set; }

    /// <summary>Audio codec written into the file: aac, opus, flac or pcm_s16le.</summary>
    public string AudioCodec { get; set; } = "aac";

    public int AudioBitrateKbps { get; set; } = 192;

    /// <summary>Output audio resample rate; 0 keeps the captured rate.</summary>
    public int AudioSampleRate { get; set; }

    /// <summary>Output audio channel count; 0 keeps the captured layout.</summary>
    public int AudioChannels { get; set; }

    /// <summary>Extra ffmpeg arguments appended to the video encode command.</summary>
    public string ExtraArgs { get; set; } = string.Empty;

    /// <summary>Constant-rate output by default; wall-clock stamps keep duration real time while CFR edits cleaner.</summary>
    public string FrameTiming { get; set; } = "cfr";

    /// <summary>User-saved recording presets (name + full settings snapshot).</summary>
    public List<RecordingPreset> UserPresets { get; set; } = [];
}

/// <summary>One named user recording preset (a full <see cref="FfmpegSettings"/> snapshot).</summary>
public sealed class RecordingPreset
{
    public string Name { get; set; } = string.Empty;
    public FfmpegSettings Values { get; set; } = new();
}

/// <summary>
/// Tiny JSON store for <see cref="AppSettings"/>. Missing or corrupt files degrade to defaults
/// (Auto) instead of failing startup — settings are a preference, never a gate.
/// </summary>
public static class AppSettingsStore
{
    /// <summary>[Query] Default settings file path (%LocalAppData%/OpenVJ/settings.json).</summary>
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenVJ", "settings.json");

    /// <summary>[Query] Loads settings from <paramref name="path"/> (default location when null).</summary>
    public static AppSettings Load(string? path = null)
    {
        try
        {
            string file = path ?? DefaultPath;
            if (!File.Exists(file))
                return new AppSettings();

            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(file));
            JsonElement root = document.RootElement;
            AppSettings settings = new();
            if (root.TryGetProperty("renderAdapter", out JsonElement adapter)
                && adapter.ValueKind == JsonValueKind.String
                && RenderAdapterIdentity.TryParse(adapter.GetString(), out RenderAdapterIdentity identity))
            {
                settings.RenderAdapter = identity;
            }

            if (root.TryGetProperty("renderTearing", out JsonElement tearing)
                && tearing.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                settings.RenderTearing = tearing.GetBoolean();
            }

            if (root.TryGetProperty("ffmpeg", out JsonElement ffmpeg)
                && ffmpeg.ValueKind == JsonValueKind.Object)
            {
                settings.Ffmpeg = JsonSerializer.Deserialize<FfmpegSettings>(
                    ffmpeg.GetRawText(), JsonOptions) ?? new FfmpegSettings();
            }

            if (root.TryGetProperty("autosaveMinutes", out JsonElement autosaveMinutes)
                && autosaveMinutes.ValueKind == JsonValueKind.Number
                && autosaveMinutes.TryGetInt32(out int minutes))
            {
                settings.AutosaveMinutes = Math.Clamp(minutes, 0, 60);
            }

            if (root.TryGetProperty("autosaveMode", out JsonElement autosaveMode)
                && autosaveMode.ValueKind == JsonValueKind.String)
            {
                string? mode = autosaveMode.GetString();
                if (mode is "separate" or "project" or "appdata")
                    settings.AutosaveMode = mode;
            }

            if (root.TryGetProperty("throttlePreviewOnRecord", out JsonElement throttlePreview)
                && throttlePreview.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                settings.ThrottlePreviewOnRecord = throttlePreview.GetBoolean();
            }

            return settings;
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidOperationException or NotSupportedException)
        {
            // Corrupt or unreadable settings degrade to Auto below.
        }

        return new AppSettings();
    }

    /// <summary>[Query] Autosave target for <paramref name="mode"/>: "project" is the project file itself (null
    /// when untitled), "separate" is a sibling .autosave file next to it (appdata when untitled), "appdata" is
    /// the single shared file under %LocalAppData%/OpenVJ. Unknown modes degrade to "separate".</summary>
    public static string? AutosavePath(string? mode, string? projectPath)
    {
        string appData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenVJ", "autosave.json");
        return mode switch
        {
            "project" => projectPath,
            "appdata" => appData,
            _ => projectPath is null
                ? appData
                : Path.Combine(
                    Path.GetDirectoryName(projectPath) ?? string.Empty,
                    Path.GetFileNameWithoutExtension(projectPath) + ".autosave.json"),
        };
    }

    /// <summary>[Command] Persists <paramref name="settings"/> to <paramref name="path"/> (default location when null).</summary>
    public static void Save(AppSettings settings, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string file = path ?? DefaultPath;
        string? directory = Path.GetDirectoryName(file);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        Dictionary<string, object?> payload = new()
        {
            ["version"] = 1,
            ["renderAdapter"] = settings.RenderAdapter?.ToString(),
            ["renderTearing"] = settings.RenderTearing,
            ["ffmpeg"] = JsonSerializer.SerializeToElement(settings.Ffmpeg, JsonOptions),
            ["autosaveMinutes"] = Math.Clamp(settings.AutosaveMinutes, 0, 60),
            ["autosaveMode"] = settings.AutosaveMode is "project" or "appdata" ? settings.AutosaveMode : "separate",
            ["throttlePreviewOnRecord"] = settings.ThrottlePreviewOnRecord,
        };
        File.WriteAllText(file, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };
}
