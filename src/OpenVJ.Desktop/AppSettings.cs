using System.Text.Json;
using OpenVJ.Platform.Contract;

namespace OpenVJ.Desktop;

/// <summary>Machine-level app settings persisted next to the SMPL models (%LocalAppData%/OpenVJ/settings.json).</summary>
public sealed class AppSettings
{
    /// <summary>Saved render-adapter preference, or null for Auto (first hardware adapter).</summary>
    public RenderAdapterIdentity? RenderAdapter { get; set; }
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
            if (root.TryGetProperty("renderAdapter", out JsonElement adapter)
                && adapter.ValueKind == JsonValueKind.String
                && RenderAdapterIdentity.TryParse(adapter.GetString(), out RenderAdapterIdentity identity))
            {
                return new AppSettings { RenderAdapter = identity };
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidOperationException)
        {
            // Corrupt or unreadable settings degrade to Auto below.
        }

        return new AppSettings();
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
        };
        File.WriteAllText(file, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
    }
}
