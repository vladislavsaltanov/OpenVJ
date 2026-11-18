using System.Text.Json;

namespace OpenVJ.Inference;

/// <summary>
/// Per-machine cache of the first-run provider race (spec §8.3, step-4 §2): <c>openvj.machine.json</c> next to
/// the executable, holding the provider this machine measured fastest. Loading only accepts a provider this
/// build can append, so a stale or hand-edited file means "benchmark me" instead of pinning an unusable EP.
/// </summary>
public readonly record struct MachineProfile(string MaskProvider, double MeasuredMs)
{
    /// <summary>File name inside the application folder.</summary>
    public const string FileName = "openvj.machine.json";

    /// <summary>DirectML, appended by name — the only form the DML build accepts (step-4 §0).</summary>
    public const string DmlProvider = "DmlExecutionProvider";

    /// <summary>
    /// The default CPU EP. Appending this name throws on the DML build ("unknown provider name"), so CPU is
    /// requested by appending nothing at all.
    /// </summary>
    public const string CpuProvider = "CPUExecutionProvider";

    private const string MaskProviderKey = "maskProvider";
    private const string MeasuredMsKey = "measuredMs";

    /// <summary>[Query] Cache location in production; tests always pass their own path instead.</summary>
    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, FileName);

    /// <summary>[Query] True when this build can serve the provider, i.e. the name is safe to append.</summary>
    public static bool IsSupportedProvider(string? provider) => provider is DmlProvider or CpuProvider;

    /// <summary>
    /// [Query] Reads the cached choice. False means "benchmark": the file is missing, unreadable, corrupt, or
    /// names a provider this build cannot append. Reading never throws and never writes.
    /// </summary>
    public static bool TryLoad(string path, out MachineProfile profile)
    {
        profile = default;

        try
        {
            if (!File.Exists(path))
                return false;

            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty(MaskProviderKey, out JsonElement providerElement)
                || providerElement.ValueKind != JsonValueKind.String)
                return false;

            string? provider = providerElement.GetString();
            if (!IsSupportedProvider(provider))
                return false;

            // A missing or non-numeric measurement keeps the provider (an explicit choice wins) and only leaves
            // the frame-rate cell at zero until the next race.
            double measuredMs = root.TryGetProperty(MeasuredMsKey, out JsonElement measuredElement)
                && measuredElement.ValueKind == JsonValueKind.Number
                && measuredElement.TryGetDouble(out double value)
                    ? value
                    : 0;

            profile = new MachineProfile(provider!, measuredMs);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // A corrupt or locked cache must never fail the start: the benchmark is the fallback.
            return false;
        }
    }

    /// <summary>
    /// [Command] Persists the choice; false when the folder refuses the write (an install under Program Files, a
    /// read-only volume). The caller keeps the in-memory result, so a failed write only costs a re-race.
    /// </summary>
    public bool TrySave(string path)
    {
        try
        {
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            using FileStream stream = File.Create(path);
            using Utf8JsonWriter writer = new(stream, new JsonWriterOptions { Indented = true });
            writer.WriteStartObject();
            writer.WriteString(MaskProviderKey, MaskProvider);
            writer.WriteNumber(MeasuredMsKey, MeasuredMs);
            writer.WriteEndObject();
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }
}
