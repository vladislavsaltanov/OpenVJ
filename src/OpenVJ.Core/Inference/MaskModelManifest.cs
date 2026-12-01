using System.Text.Json;

namespace OpenVJ.Core.Inference;

/// <summary>Declarative primary model descriptor parsed from <c>models/models.manifest.json</c>.</summary>
public sealed record MaskModelEntry(
    string Id,
    string Contract,
    string File,
    int InputSize,
    float DownsampleRatio,
    string License,
    long ByteSize,
    string Sha256,
    string SourceUrl);

/// <summary>Declarative fallback stand-in descriptor parsed from <c>models/models.manifest.json</c>.</summary>
public sealed record MaskStandInEntry(
    string Id,
    string Contract,
    string File,
    int InputSize);

/// <summary>Parsed <c>openvj.models/1</c> manifest pairing primary weights with the lightweight stand-in fallback.</summary>
public sealed record MaskModelManifest(MaskModelEntry Mask, MaskStandInEntry? FallbackStandin)
{
    public const string SupportedSchema = "openvj.models/1";

    /// <summary>[Query] Reads and validates a manifest file; returns false cleanly on missing or corrupt JSON.</summary>
    public static bool TryLoad(string path, out MaskModelManifest? manifest)
    {
        manifest = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;

        try
        {
            using FileStream stream = File.OpenRead(path);
            using JsonDocument doc = JsonDocument.Parse(stream);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryGetString(root, "schema", out string schema)
                || !string.Equals(schema, SupportedSchema, StringComparison.Ordinal)
                || !root.TryGetProperty("mask", out JsonElement maskEl)
                || maskEl.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!TryGetString(maskEl, "id", out string id)
                || !TryGetString(maskEl, "contract", out string contract)
                || !TryGetString(maskEl, "file", out string file)
                || !maskEl.TryGetProperty("inputSize", out JsonElement inputSizeEl)
                || !inputSizeEl.TryGetInt32(out int inputSize) || inputSize <= 0
                || !maskEl.TryGetProperty("downsampleRatio", out JsonElement dsEl)
                || !dsEl.TryGetSingle(out float downsampleRatio) || downsampleRatio <= 0f
                || !maskEl.TryGetProperty("byteSize", out JsonElement byteSizeEl)
                || !byteSizeEl.TryGetInt64(out long byteSize) || byteSize <= 0
                || !TryGetString(maskEl, "sha256", out string sha256))
            {
                return false;
            }

            _ = TryGetString(maskEl, "license", out string license);
            _ = TryGetString(maskEl, "sourceUrl", out string sourceUrl);

            MaskStandInEntry? standin = null;
            if (root.TryGetProperty("fallbackStandin", out JsonElement standEl)
                && standEl.ValueKind == JsonValueKind.Object
                && TryGetString(standEl, "id", out string sId)
                && TryGetString(standEl, "contract", out string sContract)
                && TryGetString(standEl, "file", out string sFile)
                && standEl.TryGetProperty("inputSize", out JsonElement sSizeEl)
                && sSizeEl.TryGetInt32(out int sInputSize) && sInputSize > 0)
            {
                standin = new MaskStandInEntry(sId, sContract, sFile, sInputSize);
            }

            manifest = new MaskModelManifest(
                new MaskModelEntry(id, contract, file, inputSize, downsampleRatio, license, byteSize, sha256, sourceUrl),
                standin);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException)
        {
            return false;
        }
    }

    private static bool TryGetString(JsonElement obj, string property, out string value)
    {
        value = string.Empty;
        if (!obj.TryGetProperty(property, out JsonElement el) || el.ValueKind != JsonValueKind.String)
            return false;
        string? raw = el.GetString();
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        value = raw;
        return true;
    }
}
