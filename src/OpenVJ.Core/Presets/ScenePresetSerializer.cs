using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Core.Presets;

/// <summary>
/// <c>scene/2</c> reader and writer (spec §14). Hand-written over <see cref="Utf8JsonWriter"/> and
/// <see cref="JsonDocument"/> rather than <c>JsonSerializer</c>: the wire shape is a pinned contract (key order,
/// omitted <c>params</c>, scalar-vs-array params), and Core stays reflection-free so the NativeAOT VCam host can
/// link it later without trim warnings.
/// </summary>
public static class ScenePresetSerializer
{
    /// <summary>
    /// Two-space indent so a saved preset diffs by parameter line. LF is pinned instead of the platform default,
    /// so the same scene produces the same bytes on every machine. Relaxed escaping keeps user titles (often
    /// Cyrillic) readable; only the HTML-sensitive set is relaxed, JSON structure is still escaped.
    /// </summary>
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

    /// <summary>
    /// [Query] Scene to pinned <c>scene/2</c> text. Deterministic: node and edge order follow the graph, param
    /// keys are ordinal-sorted, and no timestamp or environment value enters the document.
    /// </summary>
    public static string Serialize(ScenePreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        if (preset.SchemaVersion != ScenePreset.CurrentSchemaVersion)
        {
            throw new ScenePresetException(
                $"unsupported schemaVersion {preset.SchemaVersion}; this build writes schemaVersion " +
                $"{ScenePreset.CurrentSchemaVersion} ('{ScenePreset.SchemaId}')");
        }

        SceneGraph graph = preset.Graph;
        if (graph is null)
            throw new ScenePresetException("the preset has no graph");

        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", ScenePreset.SchemaId);
            writer.WriteNumber("schemaVersion", preset.SchemaVersion);
            writer.WriteString("id", preset.Id);
            writer.WriteString("title", preset.Title);

            writer.WriteStartArray("nodes");
            foreach (SceneNode node in graph.Nodes)
                WriteNode(writer, node);
            writer.WriteEndArray();

            writer.WriteStartArray("edges");
            foreach (SceneEdge edge in graph.Edges)
                WriteEdge(writer, edge);
            writer.WriteEndArray();

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>
    /// [Query] Text to scene. Every malformed document leaves through <see cref="ScenePresetException"/>; the
    /// original <see cref="SceneValidationException"/> message is kept verbatim so the UI can show it unchanged.
    /// </summary>
    public static ScenePreset Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new ScenePresetException("the preset is empty");

        using JsonDocument document = ParseDocument(json);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new ScenePresetException("the preset root must be a JSON object");

        RequireSchema(root);
        int schemaVersion = RequireSchemaVersion(root);

        SceneNode[] nodes = ReadNodes(root);
        SceneEdge[] edges = ReadEdges(root);

        SceneGraph graph;
        try
        {
            graph = SceneGraph.Create(nodes, edges);
        }
        catch (SceneValidationException ex)
        {
            // Parse, don't validate: the graph owns id/endpoint/port/cycle rules, the preset only carries them.
            throw new ScenePresetException(ex.Message, ex);
        }

        return new ScenePreset
        {
            Id = OptionalString(root, "id") ?? string.Empty,
            Title = OptionalString(root, "title") ?? string.Empty,
            SchemaVersion = schemaVersion,
            Graph = graph,
        };
    }

    /// <summary>[Command] Writes the preset to <paramref name="path"/> as UTF-8 with no BOM.</summary>
    public static void Save(ScenePreset preset, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        // Write beside the target and swap it in: a crash mid-write must not truncate the bank slot's preset.
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, Serialize(preset));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>
    /// [Query] Reads a preset from <paramref name="path"/>. File-system failures stay as their own exceptions —
    /// a missing or locked file is a caller problem, not a malformed scene.
    /// </summary>
    public static ScenePreset Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Deserialize(File.ReadAllText(path));
    }

    private static JsonDocument ParseDocument(string json)
    {
        try
        {
            return JsonDocument.Parse(json, ParseOptions);
        }
        catch (JsonException ex)
        {
            throw new ScenePresetException($"the preset is not valid JSON: {ex.Message}", ex);
        }
    }

    private static void RequireSchema(JsonElement root)
    {
        if (!root.TryGetProperty("schema", out JsonElement schema) || schema.ValueKind != JsonValueKind.String)
        {
            throw new ScenePresetException(
                $"the preset has no 'schema' string; this build reads '{ScenePreset.SchemaId}'");
        }

        string actual = schema.GetString() ?? string.Empty;
        if (!string.Equals(actual, ScenePreset.SchemaId, StringComparison.Ordinal))
            throw new ScenePresetException($"unsupported schema '{actual}'; only '{ScenePreset.SchemaId}' is supported");
    }

    private static int RequireSchemaVersion(JsonElement root)
    {
        if (!root.TryGetProperty("schemaVersion", out JsonElement version)
            || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out int value))
        {
            throw new ScenePresetException(
                $"the preset has no integer 'schemaVersion'; this build reads schemaVersion " +
                $"{ScenePreset.CurrentSchemaVersion} ('{ScenePreset.SchemaId}')");
        }

        if (value != ScenePreset.CurrentSchemaVersion)
        {
            throw new ScenePresetException(
                $"unsupported schemaVersion {value}; this build reads schemaVersion " +
                $"{ScenePreset.CurrentSchemaVersion} ('{ScenePreset.SchemaId}')");
        }

        return value;
    }

    private static SceneNode[] ReadNodes(JsonElement root)
    {
        if (!root.TryGetProperty("nodes", out JsonElement nodes) || nodes.ValueKind != JsonValueKind.Array)
            throw new ScenePresetException("the preset has no 'nodes' array");

        SceneNode[] result = new SceneNode[nodes.GetArrayLength()];
        int index = 0;
        foreach (JsonElement element in nodes.EnumerateArray())
        {
            result[index] = ReadNode(element, index);
            index++;
        }

        return result;
    }

    private static SceneNode ReadNode(JsonElement element, int index)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new ScenePresetException($"node {index} is not a JSON object");

        string instanceId = RequiredString(element, "instanceId", $"node {index}");
        string kindText = RequiredString(element, "kind", $"node '{instanceId}'");
        if (!TryParseKind(kindText, out NodeKind kind))
            throw new ScenePresetException($"node '{instanceId}' has unknown kind '{kindText}'");

        string effectId = RequiredString(element, "effectId", $"node '{instanceId}'");
        bool enabled = !element.TryGetProperty("enabled", out JsonElement enabledElement)
            || ReadEnabled(enabledElement, instanceId);

        return new SceneNode(instanceId, kind, effectId, enabled, ReadParams(element, instanceId),
            ReadPosition(element, instanceId));
    }

    private static CanvasPosition? ReadPosition(JsonElement node, string instanceId)
    {
        if (!node.TryGetProperty("pos", out JsonElement position))
            return null;
        if (position.ValueKind != JsonValueKind.Array || position.GetArrayLength() != 2)
            throw new ScenePresetException($"node '{instanceId}' has a 'pos' that is not a [x, y] pair");

        float x = ReadCoordinate(position[0], instanceId);
        float y = ReadCoordinate(position[1], instanceId);
        return new CanvasPosition(x, y);
    }

    private static float ReadCoordinate(JsonElement element, string instanceId)
    {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetSingle(out float value)
            || !float.IsFinite(value))
        {
            throw new ScenePresetException($"node '{instanceId}' has a non-numeric 'pos' coordinate");
        }

        return value;
    }

    private static bool ReadEnabled(JsonElement element, string instanceId) => element.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw new ScenePresetException($"node '{instanceId}' has a non-boolean 'enabled'"),
    };

    private static IReadOnlyDictionary<string, ParamValue> ReadParams(JsonElement node, string instanceId)
    {
        if (!node.TryGetProperty("params", out JsonElement parameters))
            return SceneNode.EmptyParams;
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new ScenePresetException($"node '{instanceId}' has a non-object 'params'");

        Dictionary<string, ParamValue> result = new(StringComparer.Ordinal);
        foreach (JsonProperty property in parameters.EnumerateObject())
        {
            if (!result.TryAdd(property.Name, ReadParamValue(property.Value, instanceId, property.Name)))
                throw new ScenePresetException($"node '{instanceId}' repeats param '{property.Name}'");
        }

        return result;
    }

    /// <summary>
    /// Accepts both forms: a bare number for a single slot and an array for a vector, so a hand-edited preset
    /// may write either. Array length carries the slot count, which is all a <see cref="ParamValue"/> holds.
    /// </summary>
    private static ParamValue ReadParamValue(JsonElement element, string instanceId, string paramId)
    {
        if (element.ValueKind == JsonValueKind.Number)
            return ParamValue.Of(ReadSlot(element, instanceId, paramId));

        if (element.ValueKind != JsonValueKind.Array)
            throw new ScenePresetException($"param '{instanceId}/{paramId}' must be a number or an array");

        Span<float> slots = stackalloc float[4];
        int count = 0;
        foreach (JsonElement slot in element.EnumerateArray())
        {
            if (count == slots.Length)
                throw new ScenePresetException($"param '{instanceId}/{paramId}' has more than 4 slots");
            slots[count] = ReadSlot(slot, instanceId, paramId);
            count++;
        }

        return count switch
        {
            1 => ParamValue.Of(slots[0]),
            2 => new ParamValue(slots[0], slots[1]),
            3 => new ParamValue(slots[0], slots[1], slots[2]),
            4 => new ParamValue(slots[0], slots[1], slots[2], slots[3]),
            _ => throw new ScenePresetException($"param '{instanceId}/{paramId}' has an empty array"),
        };
    }

    private static float ReadSlot(JsonElement element, string instanceId, string paramId)
    {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetSingle(out float value))
            throw new ScenePresetException($"param '{instanceId}/{paramId}' holds a value that is not a number");

        return value;
    }

    private static SceneEdge[] ReadEdges(JsonElement root)
    {
        if (!root.TryGetProperty("edges", out JsonElement edges) || edges.ValueKind != JsonValueKind.Array)
            throw new ScenePresetException("the preset has no 'edges' array");

        SceneEdge[] result = new SceneEdge[edges.GetArrayLength()];
        int index = 0;
        foreach (JsonElement element in edges.EnumerateArray())
        {
            result[index] = ReadEdge(element, index);
            index++;
        }

        return result;
    }

    private static SceneEdge ReadEdge(JsonElement element, int index)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new ScenePresetException($"edge {index} is not a JSON object");

        string from = RequiredString(element, "from", $"edge {index}");
        string to = RequiredString(element, "to", $"edge {index}");

        // Port 0 is the single input of a non-merge node, so a hand-written edge may omit it.
        int toPort = 0;
        if (element.TryGetProperty("toPort", out JsonElement port) && !port.TryGetInt32(out toPort))
            throw new ScenePresetException($"edge {index} has a non-integer 'toPort'");

        return new SceneEdge(from, to, toPort);
    }

    private static string RequiredString(JsonElement element, string name, string owner)
    {
        if (!element.TryGetProperty(name, out JsonElement property) || property.ValueKind != JsonValueKind.String)
            throw new ScenePresetException($"{owner} has no '{name}' string");

        return property.GetString() ?? string.Empty;
    }

    private static string? OptionalString(JsonElement element, string name)
        => element.TryGetProperty(name, out JsonElement property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static void WriteNode(Utf8JsonWriter writer, SceneNode node)
    {
        writer.WriteStartObject();
        writer.WriteString("instanceId", node.InstanceId);
        writer.WriteString("kind", KindName(node.Kind));
        writer.WriteString("effectId", node.EffectId);
        writer.WriteBoolean("enabled", node.Enabled);

        if (node.Position is { } position)
        {
            // Optional: a scene laid out by rank carries no "pos", so the file stays free of shell state.
            writer.WriteStartArray("pos");
            writer.WriteNumberValue(position.X);
            writer.WriteNumberValue(position.Y);
            writer.WriteEndArray();
        }

        if (node.Params is { Count: > 0 })
        {
            writer.WriteStartObject("params");
            foreach (KeyValuePair<string, ParamValue> parameter in node.Params.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                writer.WritePropertyName(parameter.Key);
                WriteParamValue(writer, parameter.Value);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    /// <summary>
    /// Single-slot params stay bare numbers so the file reads like a parameter list; a vector writes only the
    /// slots it actually uses, so a Vec2 is <c>[x, y]</c> and a Color is <c>[x, y, z, w]</c>.
    /// </summary>
    private static void WriteParamValue(Utf8JsonWriter writer, ParamValue value)
    {
        int slots = value.W != 0f ? 4
            : value.Z != 0f ? 3
            : value.Y != 0f ? 2
            : 1;

        if (slots == 1)
        {
            writer.WriteNumberValue(value.X);
            return;
        }

        writer.WriteStartArray();
        writer.WriteNumberValue(value.X);
        writer.WriteNumberValue(value.Y);
        if (slots > 2)
            writer.WriteNumberValue(value.Z);
        if (slots > 3)
            writer.WriteNumberValue(value.W);
        writer.WriteEndArray();
    }

    private static void WriteEdge(Utf8JsonWriter writer, SceneEdge edge)
    {
        writer.WriteStartObject();
        writer.WriteString("from", edge.FromInstanceId);
        writer.WriteString("to", edge.ToInstanceId);
        writer.WriteNumber("toPort", edge.ToPort);
        writer.WriteEndObject();
    }

    private static string KindName(NodeKind kind) => kind switch
    {
        NodeKind.Source => "source",
        NodeKind.Effect => "effect",
        NodeKind.Merge => "merge",
        NodeKind.Output => "output",
        _ => throw new ScenePresetException($"unknown node kind '{kind}'"),
    };

    /// <summary>Tolerant read of the pinned lowercase names: a hand-edited preset may differ in case only.</summary>
    private static bool TryParseKind(string text, out NodeKind kind)
    {
        if (Matches(text, "source"))
        {
            kind = NodeKind.Source;
            return true;
        }

        if (Matches(text, "effect"))
        {
            kind = NodeKind.Effect;
            return true;
        }

        if (Matches(text, "merge"))
        {
            kind = NodeKind.Merge;
            return true;
        }

        if (Matches(text, "output"))
        {
            kind = NodeKind.Output;
            return true;
        }

        kind = default;
        return false;

        static bool Matches(string value, string name)
            => string.Equals(value, name, StringComparison.OrdinalIgnoreCase);
    }
}
