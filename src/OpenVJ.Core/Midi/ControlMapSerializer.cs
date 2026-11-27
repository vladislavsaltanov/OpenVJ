using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace OpenVJ.Core.Midi;

/// <summary>
/// <c>OpenVJ.map/1</c> reader and writer (spec §12.2, §12.7). Hand-written over <see cref="Utf8JsonWriter"/> and
/// <see cref="JsonDocument"/> so Core stays reflection-free and deterministic.
/// </summary>
public static class ControlMapSerializer
{
    public const string SchemaId = "OpenVJ.map/1";
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonDocumentOptions ParseOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>[Query] Serializes a controller map to pinned <c>OpenVJ.map/1</c> JSON.</summary>
    public static string Serialize(string id, IReadOnlyList<ControlMappingEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", SchemaId);
            writer.WriteNumber("schemaVersion", CurrentSchemaVersion);
            writer.WriteString("id", id ?? string.Empty);

            writer.WriteStartArray("entries");
            foreach (ControlMappingEntry entry in entries)
            {
                writer.WriteStartObject();
                writer.WriteStartObject("target");
                writer.WriteString("kind", entry.Target.Kind.ToString());
                if (!string.IsNullOrEmpty(entry.Target.InstanceId))
                    writer.WriteString("instanceId", entry.Target.InstanceId);
                if (!string.IsNullOrEmpty(entry.Target.ParamId))
                    writer.WriteString("paramId", entry.Target.ParamId);
                if (entry.Target.Component != 0)
                    writer.WriteNumber("component", entry.Target.Component);
                if (entry.Target.BankIndex != 0)
                    writer.WriteNumber("bankIndex", entry.Target.BankIndex);
                writer.WriteEndObject();

                writer.WriteStartObject("binding");
                writer.WriteString("portId", entry.Binding.PortId);
                writer.WriteString("kind", entry.Binding.Kind.ToString());
                writer.WriteNumber("channel", entry.Binding.Channel);
                writer.WriteNumber("number", entry.Binding.Number);
                writer.WriteString("mode", entry.Binding.Mode.ToString());
                writer.WriteString("curve", entry.Binding.Curve.ToString());
                writer.WriteNumber("min", entry.Binding.Min);
                writer.WriteNumber("max", entry.Binding.Max);
                writer.WriteBoolean("softTakeover", entry.Binding.SoftTakeover);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>[Query] Parses an <c>OpenVJ.map/1</c> document; throws <see cref="ControlMapException"/> on error.</summary>
    public static (string Id, IReadOnlyList<ControlMappingEntry> Entries) Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new ControlMapException("the control map is empty");

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, ParseOptions);
        }
        catch (JsonException ex)
        {
            throw new ControlMapException($"the control map is not valid JSON: {ex.Message}", ex);
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new ControlMapException("the control map root must be a JSON object");

            string schema = RequiredString(root, "schema", "control map");
            if (!string.Equals(schema, SchemaId, StringComparison.Ordinal))
                throw new ControlMapException($"unsupported schema '{schema}'; expected '{SchemaId}'");

            if (!root.TryGetProperty("schemaVersion", out JsonElement ver)
                || ver.ValueKind != JsonValueKind.Number
                || !ver.TryGetInt32(out int version)
                || version != CurrentSchemaVersion)
            {
                throw new ControlMapException($"unsupported schemaVersion; expected {CurrentSchemaVersion}");
            }

            string id = OptionalString(root, "id") ?? string.Empty;
            if (!root.TryGetProperty("entries", out JsonElement array) || array.ValueKind != JsonValueKind.Array)
                throw new ControlMapException("the control map has no 'entries' array");

            ControlMappingEntry[] entries = new ControlMappingEntry[array.GetArrayLength()];
            int index = 0;
            foreach (JsonElement item in array.EnumerateArray())
            {
                entries[index] = ReadEntry(item, index);
                index++;
            }

            return (id, entries);
        }
    }

    /// <summary>[Command] Atomically saves a control map to <paramref name="path"/>.</summary>
    public static void Save(string id, IReadOnlyList<ControlMappingEntry> entries, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, Serialize(id, entries));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>[Query] Reads and validates a control map from <paramref name="path"/>.</summary>
    public static (string Id, IReadOnlyList<ControlMappingEntry> Entries) Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Deserialize(File.ReadAllText(path));
    }

    private static ControlMappingEntry ReadEntry(JsonElement item, int index)
    {
        string owner = $"entry {index}";
        if (item.ValueKind != JsonValueKind.Object)
            throw new ControlMapException($"{owner} is not a JSON object");
        if (!item.TryGetProperty("target", out JsonElement targetEl) || targetEl.ValueKind != JsonValueKind.Object)
            throw new ControlMapException($"{owner} has no 'target' object");
        if (!item.TryGetProperty("binding", out JsonElement bindEl) || bindEl.ValueKind != JsonValueKind.Object)
            throw new ControlMapException($"{owner} has no 'binding' object");

        ControlTarget target = new(
            RequiredEnum<ControlTargetKind>(targetEl, "kind", owner + " target"),
            OptionalString(targetEl, "instanceId", owner + " target") ?? string.Empty,
            OptionalString(targetEl, "paramId", owner + " target") ?? string.Empty,
            OptionalInt(targetEl, "component", owner + " target") ?? 0,
            OptionalInt(targetEl, "bankIndex", owner + " target") ?? 0);

        ControlBinding binding = new(
            OptionalString(bindEl, "portId", owner + " binding") ?? string.Empty,
            RequiredEnum<MidiKind>(bindEl, "kind", owner + " binding"),
            OptionalInt(bindEl, "channel", owner + " binding") ?? 0,
            OptionalInt(bindEl, "number", owner + " binding") ?? 0,
            OptionalEnum(bindEl, "mode", BindMode.Direct, owner + " binding"),
            OptionalEnum(bindEl, "curve", MappingCurve.Linear, owner + " binding"),
            OptionalFloat(bindEl, "min", owner + " binding") ?? 0f,
            OptionalFloat(bindEl, "max", owner + " binding") ?? 1f,
            OptionalBool(bindEl, "softTakeover", false, owner + " binding"));

        return new ControlMappingEntry(target, binding);
    }

    private static string RequiredString(JsonElement element, string name, string owner)
    {
        if (!element.TryGetProperty(name, out JsonElement prop) || prop.ValueKind != JsonValueKind.String)
            throw new ControlMapException($"{owner} has no '{name}' string");
        return prop.GetString() ?? string.Empty;
    }

    private static string? OptionalString(JsonElement element, string name)
        => element.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static string? OptionalString(JsonElement element, string name, string owner)
    {
        if (!element.TryGetProperty(name, out JsonElement prop))
            return null;
        if (prop.ValueKind != JsonValueKind.String)
            throw new ControlMapException($"{owner} '{name}' must be a string");
        return prop.GetString();
    }

    private static int? OptionalInt(JsonElement element, string name, string owner)
    {
        if (!element.TryGetProperty(name, out JsonElement prop))
            return null;
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out int val))
            throw new ControlMapException($"{owner} '{name}' must be an integer");
        return val;
    }

    private static float? OptionalFloat(JsonElement element, string name, string owner)
    {
        if (!element.TryGetProperty(name, out JsonElement prop))
            return null;
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetSingle(out float val) || !float.IsFinite(val))
            throw new ControlMapException($"{owner} '{name}' must be a finite number");
        return val;
    }

    private static bool OptionalBool(JsonElement element, string name, bool fallback, string owner)
    {
        if (!element.TryGetProperty(name, out JsonElement prop))
            return fallback;
        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new ControlMapException($"{owner} '{name}' must be a boolean"),
        };
    }

    private static TEnum RequiredEnum<TEnum>(JsonElement element, string name, string owner) where TEnum : struct, Enum
    {
        string text = RequiredString(element, name, owner);
        if (!Enum.TryParse(text, ignoreCase: true, out TEnum value) || !Enum.IsDefined(value))
            throw new ControlMapException($"{owner} has unknown {name} '{text}'");
        return value;
    }

    private static TEnum OptionalEnum<TEnum>(JsonElement element, string name, TEnum fallback, string owner)
        where TEnum : struct, Enum
    {
        if (!element.TryGetProperty(name, out JsonElement prop) || prop.ValueKind != JsonValueKind.String)
            return fallback;
        string text = prop.GetString() ?? string.Empty;
        if (!Enum.TryParse(text, ignoreCase: true, out TEnum value) || !Enum.IsDefined(value))
            throw new ControlMapException($"{owner} has unknown {name} '{text}'");
        return value;
    }
}

public sealed class ControlMapException : Exception
{
    public ControlMapException(string message) : base(message) { }
    public ControlMapException(string message, Exception inner) : base(message, inner) { }
}
