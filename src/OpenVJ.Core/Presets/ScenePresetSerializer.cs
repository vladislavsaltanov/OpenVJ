using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using OpenVJ.Core.Modulation;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Core.Presets;

/// <summary>
/// <c>scene/3</c> reader and writer, migrating <c>scene/2</c> on load (spec §11.3, §14). Hand-written over <see cref="Utf8JsonWriter"/> and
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
    /// [Query] Scene to pinned <c>scene/3</c> text. Deterministic: node and edge order follow the graph, param
    /// keys are ordinal-sorted, and no timestamp or environment value enters the document. Optional banks, transport
    /// and modulation sections are omitted when empty so single-graph presets keep their minimal wire bytes.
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

            if (preset.MappingProfile is { Length: > 0 } profile)
                writer.WriteString("mappingProfile", profile);

            if (preset.Transport is { } transport)
                WriteTransport(writer, transport);

            WriteGraphMembers(writer, graph);

            if (preset.Sources is { Count: > 0 } sources)
                WriteSources(writer, sources);

            if (preset.Routes is { Count: > 0 } routes)
                WriteRoutes(writer, routes);

            if (preset.Banks is { Count: > 0 } banks)
                WriteBanks(writer, banks);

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

        RequireSchema(root, out string schema);
        int schemaVersion = RequireSchemaVersion(root, schema);
        bool isLegacyV2 = string.Equals(schema, ScenePreset.LegacySchemaId, StringComparison.Ordinal);
        string? mappingProfile = OptionalString(root, "mappingProfile");
        PresetTransport? transport = ReadTransport(root);
        PresetBank[] banks = ReadBanks(root, isLegacyV2);

        SceneGraph graph;
        ModSource[] sources = ReadSources(root, "the preset");
        ModRoute[] routes = ReadRoutes(root, "the preset");
        if (root.TryGetProperty("nodes", out _) || root.TryGetProperty("edges", out _) || banks.Length == 0)
        {
            graph = ReadValidatedGraph(root, "the preset");
            if (isLegacyV2)
                graph = ScenePresetMigration.MigrateV2ToV3(graph, sources, routes);
        }
        else
        {
            // A multi-bank show preset may omit top-level nodes/edges; bank 0 supplies the primary graph.
            graph = banks[0].Graph;
        }

        return new ScenePreset
        {
            Id = OptionalString(root, "id") ?? string.Empty,
            Title = OptionalString(root, "title") ?? string.Empty,
            SchemaVersion = ScenePreset.CurrentSchemaVersion,
            Graph = graph,
            Banks = banks,
            Sources = isLegacyV2 ? Array.Empty<ModSource>() : sources,
            Routes = isLegacyV2 ? Array.Empty<ModRoute>() : routes,
            Transport = transport,
            MappingProfile = mappingProfile,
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

    private static void RequireSchema(JsonElement root, out string actual)
    {
        if (!root.TryGetProperty("schema", out JsonElement schema) || schema.ValueKind != JsonValueKind.String)
        {
            throw new ScenePresetException(
                $"the preset has no 'schema' string; this build reads '{ScenePreset.SchemaId}' or '{ScenePreset.LegacySchemaId}'");
        }

        actual = schema.GetString() ?? string.Empty;
        if (!string.Equals(actual, ScenePreset.SchemaId, StringComparison.Ordinal)
            && !string.Equals(actual, ScenePreset.LegacySchemaId, StringComparison.Ordinal))
        {
            throw new ScenePresetException(
                $"unsupported schema '{actual}'; only '{ScenePreset.SchemaId}' (or legacy '{ScenePreset.LegacySchemaId}') is supported");
        }
    }

    private static int RequireSchemaVersion(JsonElement root, string schema)
    {
        int expected = string.Equals(schema, ScenePreset.LegacySchemaId, StringComparison.Ordinal)
            ? ScenePreset.LegacySchemaVersion
            : ScenePreset.CurrentSchemaVersion;

        if (!root.TryGetProperty("schemaVersion", out JsonElement version)
            || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out int value))
        {
            throw new ScenePresetException(
                $"the preset has no integer 'schemaVersion'; '{schema}' expects schemaVersion {expected}");
        }

        if (value != expected)
        {
            throw new ScenePresetException(
                $"unsupported schemaVersion {value} for '{schema}'; expected schemaVersion {expected}");
        }

        return value;
    }

    private static SceneGraph ReadValidatedGraph(JsonElement container, string owner)
    {
        SceneNode[] nodes = ReadNodes(container, owner);
        SceneEdge[] edges = ReadEdges(container, owner);
        (nodes, edges) = ScenePresetMigration.RewriteLegacyMathNodes(nodes, edges);
        Dictionary<string, SceneNode> byInstanceId = new(StringComparer.Ordinal);
        foreach (SceneNode node in nodes)
            byInstanceId[node.InstanceId] = node;
        ControlEdge[] controlEdges = ReadControlEdges(container, owner, byInstanceId);

        try
        {
            return SceneGraph.Create(nodes, edges, controlEdges);
        }
        catch (SceneValidationException ex)
        {
            // Parse, don't validate: the graph owns id/endpoint/port/cycle rules, the preset only carries them.
            throw new ScenePresetException(ex.Message, ex);
        }
    }

    private static SceneNode[] ReadNodes(JsonElement root, string owner)
    {
        if (!root.TryGetProperty("nodes", out JsonElement nodes) || nodes.ValueKind != JsonValueKind.Array)
            throw new ScenePresetException($"{owner} has no 'nodes' array");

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
            ReadPosition(element, instanceId), ReadAssets(element, instanceId), ReadExposedParams(element, instanceId),
            ReadGradients(element, instanceId), ReadCustom(element, instanceId));
    }

    private static CustomNodeData? ReadCustom(JsonElement node, string instanceId)
    {
        if (!node.TryGetProperty("custom", out JsonElement custom))
            return null;
        if (custom.ValueKind != JsonValueKind.Object)
            throw new ScenePresetException($"node '{instanceId}' has a non-object 'custom'");

        string owner = $"node '{instanceId}' custom";
        string code = RequiredString(custom, "code", owner);
        string input = RequiredString(custom, "input", owner);
        List<CustomArg> args = new();
        if (custom.TryGetProperty("args", out JsonElement argsElement))
        {
            if (argsElement.ValueKind != JsonValueKind.Array)
                throw new ScenePresetException($"{owner} has a non-array 'args'");
            if (argsElement.GetArrayLength() > CustomNodeRules.MaxArgs)
            {
                throw new ScenePresetException(
                    $"{owner} has more than {CustomNodeRules.MaxArgs} args");
            }

            int index = 0;
            foreach (JsonElement arg in argsElement.EnumerateArray())
            {
                if (arg.ValueKind != JsonValueKind.Object)
                    throw new ScenePresetException($"{owner} arg {index} is not an object");
                string argOwner = $"{owner} arg {index}";
                string name = RequiredString(arg, "name", argOwner);
                float defaultValue = OptionalFloat(arg, "default", argOwner) ?? 0f;
                args.Add(new CustomArg(name, defaultValue));
                index++;
            }
        }

        return new CustomNodeData(code, input, args);
    }

    private static IReadOnlyDictionary<string, GradientValue>? ReadGradients(JsonElement node, string instanceId)
    {
        if (!node.TryGetProperty("gradients", out JsonElement gradients))
            return null;
        if (gradients.ValueKind != JsonValueKind.Object)
            throw new ScenePresetException($"node '{instanceId}' has a non-object 'gradients'");

        Dictionary<string, GradientValue> result = new(StringComparer.Ordinal);
        foreach (JsonProperty property in gradients.EnumerateObject())
        {
            if (string.IsNullOrEmpty(property.Name))
                throw new ScenePresetException($"node '{instanceId}' has an empty gradient key");
            if (property.Value.ValueKind != JsonValueKind.Object)
                throw new ScenePresetException($"gradient '{instanceId}/{property.Name}' must be a JSON object");

            string owner = $"gradient '{instanceId}/{property.Name}'";
            bool step = OptionalBool(property.Value, "step", false, owner);
            if (!property.Value.TryGetProperty("stops", out JsonElement stopsEl) || stopsEl.ValueKind != JsonValueKind.Array)
                throw new ScenePresetException($"{owner} has no 'stops' array");

            int len = stopsEl.GetArrayLength();
            if (len < GradientValue.MinStops || len > GradientValue.MaxStops)
            {
                throw new ScenePresetException(
                    $"{owner} must contain {GradientValue.MinStops}..{GradientValue.MaxStops} stops, got {len}");
            }

            GradientStop[] stops = new GradientStop[len];
            int idx = 0;
            foreach (JsonElement stopEl in stopsEl.EnumerateArray())
            {
                if (stopEl.ValueKind != JsonValueKind.Object)
                    throw new ScenePresetException($"{owner} stop {idx} is not an object");
                float pos = OptionalFloat(stopEl, "pos", owner)
                    ?? throw new ScenePresetException($"{owner} stop {idx} has no 'pos'");
                if (!stopEl.TryGetProperty("color", out JsonElement colorEl) || colorEl.ValueKind != JsonValueKind.Array
                    || colorEl.GetArrayLength() is < 3 or > 4)
                {
                    throw new ScenePresetException($"{owner} stop {idx} 'color' must be [r,g,b] or [r,g,b,a]");
                }

                float r = ReadSlot(colorEl[0], instanceId, property.Name);
                float g = ReadSlot(colorEl[1], instanceId, property.Name);
                float b = ReadSlot(colorEl[2], instanceId, property.Name);
                float a = colorEl.GetArrayLength() == 4 ? ReadSlot(colorEl[3], instanceId, property.Name) : 1f;
                stops[idx++] = new GradientStop(pos, r, g, b, a);
            }

            if (!result.TryAdd(property.Name, GradientValue.Create(stops, step)))
                throw new ScenePresetException($"node '{instanceId}' repeats gradient '{property.Name}'");
        }

        return result.Count == 0 ? SceneNode.EmptyGradients : result;
    }

    private static IReadOnlyList<string> ReadExposedParams(JsonElement node, string instanceId)
    {
        if (!node.TryGetProperty("exposedParams", out JsonElement exposed))
            return SceneNode.EmptyExposedParams;
        if (exposed.ValueKind != JsonValueKind.Array)
            throw new ScenePresetException($"node '{instanceId}' has a non-array 'exposedParams'");

        int len = exposed.GetArrayLength();
        if (len == 0)
            return SceneNode.EmptyExposedParams;

        string[] result = new string[len];
        int index = 0;
        foreach (JsonElement item in exposed.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw new ScenePresetException($"node '{instanceId}' 'exposedParams' entries must be strings");
            string name = item.GetString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name))
                throw new ScenePresetException($"node '{instanceId}' has an empty 'exposedParams' entry");
            result[index++] = name;
        }

        return result;
    }

    private static IReadOnlyDictionary<string, string> ReadAssets(JsonElement node, string instanceId)
    {
        if (!node.TryGetProperty("assets", out JsonElement assets))
            return SceneNode.EmptyAssets;
        if (assets.ValueKind != JsonValueKind.Object)
            throw new ScenePresetException($"node '{instanceId}' has a non-object 'assets'");

        Dictionary<string, string> result = new(StringComparer.Ordinal);
        foreach (JsonProperty property in assets.EnumerateObject())
        {
            if (string.IsNullOrEmpty(property.Name))
                throw new ScenePresetException($"node '{instanceId}' has an empty asset key");
            if (property.Value.ValueKind != JsonValueKind.String)
                throw new ScenePresetException($"asset '{instanceId}/{property.Name}' must be a string path");

            string path = property.Value.GetString() ?? string.Empty;
            if (!result.TryAdd(property.Name, path))
                throw new ScenePresetException($"node '{instanceId}' repeats asset '{property.Name}'");
        }

        return result.Count == 0 ? SceneNode.EmptyAssets : result;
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
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetSingle(out float value) || !float.IsFinite(value))
            throw new ScenePresetException($"param '{instanceId}/{paramId}' holds a value that is not a finite number");

        return value;
    }

    private static SceneEdge[] ReadEdges(JsonElement root, string owner)
    {
        if (!root.TryGetProperty("edges", out JsonElement edges) || edges.ValueKind != JsonValueKind.Array)
            throw new ScenePresetException($"{owner} has no 'edges' array");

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
        if (element.TryGetProperty("toPort", out JsonElement port)
            && (port.ValueKind != JsonValueKind.Number || !port.TryGetInt32(out toPort)))
        {
            throw new ScenePresetException($"edge {index} has a non-integer 'toPort'");
        }

        return new SceneEdge(from, to, toPort);
    }

    private static PresetTransport? ReadTransport(JsonElement root)
    {
        if (!root.TryGetProperty("transport", out JsonElement transport))
            return null;
        if (transport.ValueKind != JsonValueKind.Object)
            throw new ScenePresetException("the preset 'transport' must be a JSON object");

        double bpm = OptionalDouble(transport, "bpm", "transport") ?? 120.0;
        if (!double.IsFinite(bpm) || bpm <= 0)
            throw new ScenePresetException("transport 'bpm' must be a positive finite number");

        int beatsPerBar = OptionalInt(transport, "beatsPerBar", "transport") ?? 4;
        if (beatsPerBar <= 0)
            throw new ScenePresetException("transport 'beatsPerBar' must be a positive integer");

        return new PresetTransport(bpm, beatsPerBar);
    }

    private static ControlEdge[] ReadControlEdges(JsonElement container, string owner,
        IReadOnlyDictionary<string, SceneNode> nodes)
    {
        if (!container.TryGetProperty("controlEdges", out JsonElement edges))
            return Array.Empty<ControlEdge>();
        if (edges.ValueKind != JsonValueKind.Array)
            throw new ScenePresetException($"{owner} 'controlEdges' must be an array");

        ControlEdge[] result = new ControlEdge[edges.GetArrayLength()];
        int index = 0;
        foreach (JsonElement element in edges.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
                throw new ScenePresetException($"{owner} controlEdge {index} is not a JSON object");

            string edgeOwner = $"{owner} controlEdge {index}";
            string from = RequiredString(element, "from", edgeOwner);
            string fromPort = RequiredString(element, "fromPort", edgeOwner);
            string to = RequiredString(element, "to", edgeOwner);
            string toTarget = RequiredString(element, "toTarget", edgeOwner);
            int component = OptionalInt(element, "component", edgeOwner) ?? 0;
            if (component is < 0 or > 3)
                throw new ScenePresetException($"{edgeOwner} 'component' must be 0..3");

            bool isSignalPort = nodes.TryGetValue(to, out SceneNode? target)
                && ControlNodeCatalog.TryGet(target.EffectId, out ControlNodeDescriptor descriptor)
                && descriptor.FindInput(toTarget) is not null;
            ControlEdge defaults = isSignalPort
                ? ControlEdge.ForPort(from, fromPort, to, toTarget)
                : ControlEdge.ForParam(from, fromPort, to, toTarget, component);
            float amount = OptionalFloat(element, "amount", edgeOwner) ?? defaults.Amount;
            float offset = OptionalFloat(element, "offset", edgeOwner) ?? defaults.Offset;
            float rangeMin = OptionalFloat(element, "rangeMin", edgeOwner) ?? defaults.RangeMin;
            float rangeMax = OptionalFloat(element, "rangeMax", edgeOwner) ?? defaults.RangeMax;
            ModCurve curve = OptionalEnum(element, "curve", defaults.Curve, edgeOwner);
            bool bipolar = OptionalBool(element, "bipolar", defaults.Bipolar, edgeOwner);
            bool bypass = OptionalBool(element, "bypass", defaults.Bypass, edgeOwner);
            bool invert = OptionalBool(element, "invert", defaults.Invert, edgeOwner);

            result[index] = defaults with
            {
                TargetComponent = component,
                Amount = amount,
                Offset = offset,
                RangeMin = rangeMin,
                RangeMax = rangeMax,
                Curve = curve,
                Bipolar = bipolar,
                Bypass = bypass,
                Invert = invert,
            };
            index++;
        }

        return result;
    }

    private static PresetBank[] ReadBanks(JsonElement root, bool isLegacyV2)
    {
        if (!root.TryGetProperty("banks", out JsonElement banks))
            return Array.Empty<PresetBank>();
        if (banks.ValueKind != JsonValueKind.Array)
            throw new ScenePresetException("the preset 'banks' must be an array");

        PresetBank[] result = new PresetBank[banks.GetArrayLength()];
        int index = 0;
        foreach (JsonElement element in banks.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
                throw new ScenePresetException($"bank {index} is not a JSON object");

            string id = RequiredString(element, "id", $"bank {index}");
            string title = OptionalString(element, "title") ?? id;
            string owner = $"bank '{id}'";
            SceneGraph graph = ReadValidatedGraph(element, owner);
            ModSource[] sources = ReadSources(element, owner);
            ModRoute[] routes = ReadRoutes(element, owner);
            if (isLegacyV2)
            {
                graph = ScenePresetMigration.MigrateV2ToV3(graph, sources, routes);
                sources = Array.Empty<ModSource>();
                routes = Array.Empty<ModRoute>();
            }
            result[index] = new PresetBank(id, title, graph, sources, routes);
            index++;
        }

        return result;
    }

    private static ModSource[] ReadSources(JsonElement container, string owner)
    {
        if (!container.TryGetProperty("sources", out JsonElement sources))
            return Array.Empty<ModSource>();
        if (sources.ValueKind != JsonValueKind.Array)
            throw new ScenePresetException($"{owner} 'sources' must be an array");

        ModSource[] result = new ModSource[sources.GetArrayLength()];
        int index = 0;
        foreach (JsonElement element in sources.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
                throw new ScenePresetException($"{owner} source {index} is not a JSON object");

            string id = RequiredString(element, "id", $"{owner} source {index}");
            string sourceOwner = $"{owner} source '{id}'";
            ModSourceKind kind = RequiredEnum<ModSourceKind>(element, "kind", sourceOwner);
            string title = OptionalString(element, "title") ?? id;
            LfoShape shape = OptionalEnum(element, "shape", LfoShape.Sine, sourceOwner);
            double rateHz = OptionalDouble(element, "rateHz", sourceOwner) ?? 0.5;
            bool tempoSynced = OptionalBool(element, "tempoSynced", false, sourceOwner);
            RandomMode random = OptionalEnum(element, "random", RandomMode.Hold, sourceOwner);
            int seed = OptionalInt(element, "seed", sourceOwner) ?? 0;
            int band = OptionalInt(element, "band", sourceOwner) ?? 0;
            float threshold = OptionalFloat(element, "threshold", sourceOwner) ?? 0.15f;
            float attackMs = OptionalFloat(element, "attackMs", sourceOwner) ?? 10f;
            float releaseMs = OptionalFloat(element, "releaseMs", sourceOwner) ?? 180f;
            bool triggerOnly = OptionalBool(element, "triggerOnly", false, sourceOwner);
            int midiChannel = OptionalInt(element, "midiChannel", sourceOwner) ?? 0;
            int midiController = OptionalInt(element, "midiController", sourceOwner) ?? 74;
            MidiMode midi = OptionalEnum(element, "midi", MidiMode.Continuous, sourceOwner);

            result[index] = new ModSource(
                id, kind, title, shape, rateHz, tempoSynced, random, seed,
                band, threshold, attackMs, releaseMs, triggerOnly,
                midiChannel, midiController, midi);
            index++;
        }

        return result;
    }

    private static ModRoute[] ReadRoutes(JsonElement container, string owner)
    {
        if (!container.TryGetProperty("routes", out JsonElement routes))
            return Array.Empty<ModRoute>();
        if (routes.ValueKind != JsonValueKind.Array)
            throw new ScenePresetException($"{owner} 'routes' must be an array");

        ModRoute[] result = new ModRoute[routes.GetArrayLength()];
        int index = 0;
        foreach (JsonElement element in routes.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
                throw new ScenePresetException($"{owner} route {index} is not a JSON object");

            string routeOwner = $"{owner} route {index}";
            string sourceId = RequiredString(element, "sourceId", routeOwner);
            string target = RequiredString(element, "target", routeOwner);
            int component = OptionalInt(element, "component", routeOwner) ?? 0;
            if (component is < 0 or > 3)
                throw new ScenePresetException($"{routeOwner} 'component' must be 0..3");

            float depth = OptionalFloat(element, "depth", routeOwner) ?? 0.5f;
            float rangeMin = OptionalFloat(element, "rangeMin", routeOwner) ?? 0f;
            float rangeMax = OptionalFloat(element, "rangeMax", routeOwner) ?? 1f;
            ModCurve curve = OptionalEnum(element, "curve", ModCurve.Linear, routeOwner);
            bool bipolar = OptionalBool(element, "bipolar", true, routeOwner);

            result[index] = new ModRoute(sourceId, target, component, depth, rangeMin, rangeMax, curve, bipolar);
            index++;
        }

        return result;
    }

    private static TEnum RequiredEnum<TEnum>(JsonElement element, string name, string owner) where TEnum : struct, Enum
    {
        string text = RequiredString(element, name, owner);
        if (!Enum.TryParse(text, ignoreCase: true, out TEnum value) || !Enum.IsDefined(value))
            throw new ScenePresetException($"{owner} has unknown {name} '{text}'");

        return value;
    }

    private static TEnum OptionalEnum<TEnum>(JsonElement element, string name, TEnum fallback, string owner)
        where TEnum : struct, Enum
    {
        if (!element.TryGetProperty(name, out JsonElement property))
            return fallback;
        if (property.ValueKind != JsonValueKind.String)
            throw new ScenePresetException($"{owner} '{name}' must be a string");

        string text = property.GetString() ?? string.Empty;
        if (!Enum.TryParse(text, ignoreCase: true, out TEnum value) || !Enum.IsDefined(value))
            throw new ScenePresetException($"{owner} has unknown {name} '{text}'");

        return value;
    }

    private static double? OptionalDouble(JsonElement element, string name, string owner)
    {
        if (!element.TryGetProperty(name, out JsonElement property))
            return null;
        if (property.ValueKind != JsonValueKind.Number || !property.TryGetDouble(out double value) || !double.IsFinite(value))
            throw new ScenePresetException($"{owner} '{name}' must be a finite number");

        return value;
    }

    private static float? OptionalFloat(JsonElement element, string name, string owner)
    {
        if (!element.TryGetProperty(name, out JsonElement property))
            return null;
        if (property.ValueKind != JsonValueKind.Number || !property.TryGetSingle(out float value) || !float.IsFinite(value))
            throw new ScenePresetException($"{owner} '{name}' must be a finite number");

        return value;
    }

    private static int? OptionalInt(JsonElement element, string name, string owner)
    {
        if (!element.TryGetProperty(name, out JsonElement property))
            return null;
        if (property.ValueKind != JsonValueKind.Number || !property.TryGetInt32(out int value))
            throw new ScenePresetException($"{owner} '{name}' must be an integer");

        return value;
    }

    private static bool OptionalBool(JsonElement element, string name, bool fallback, string owner)
    {
        if (!element.TryGetProperty(name, out JsonElement property))
            return fallback;
        return property.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new ScenePresetException($"{owner} '{name}' must be a boolean"),
        };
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

    private static void WriteGraphMembers(Utf8JsonWriter writer, SceneGraph graph)
    {
        writer.WriteStartArray("nodes");
        foreach (SceneNode node in graph.Nodes)
            WriteNode(writer, node);
        writer.WriteEndArray();

        writer.WriteStartArray("edges");
        foreach (SceneEdge edge in graph.Edges)
            WriteEdge(writer, edge);
        writer.WriteEndArray();

        if (graph.ControlEdges.Count > 0)
        {
            writer.WriteStartArray("controlEdges");
            foreach (ControlEdge edge in graph.ControlEdges)
                WriteControlEdge(writer, edge);
            writer.WriteEndArray();
        }
    }

    private static void WriteControlEdge(Utf8JsonWriter writer, ControlEdge edge)
    {
        writer.WriteStartObject();
        writer.WriteString("from", edge.FromInstanceId);
        writer.WriteString("fromPort", edge.FromPortId);
        writer.WriteString("to", edge.ToInstanceId);
        writer.WriteString("toTarget", edge.ToTargetId);
        writer.WriteNumber("component", edge.TargetComponent);
        writer.WriteNumber("amount", edge.Amount);
        writer.WriteNumber("offset", edge.Offset);
        writer.WriteNumber("rangeMin", edge.RangeMin);
        writer.WriteNumber("rangeMax", edge.RangeMax);
        writer.WriteString("curve", edge.Curve.ToString());
        writer.WriteBoolean("bipolar", edge.Bipolar);
        writer.WriteBoolean("bypass", edge.Bypass);
        if (edge.Invert)
            writer.WriteBoolean("invert", true);
        writer.WriteEndObject();
    }

    private static void WriteTransport(Utf8JsonWriter writer, PresetTransport transport)
    {
        writer.WriteStartObject("transport");
        writer.WriteNumber("bpm", transport.Bpm);
        writer.WriteNumber("beatsPerBar", transport.BeatsPerBar);
        writer.WriteEndObject();
    }

    private static void WriteBanks(Utf8JsonWriter writer, IReadOnlyList<PresetBank> banks)
    {
        writer.WriteStartArray("banks");
        foreach (PresetBank bank in banks)
        {
            writer.WriteStartObject();
            writer.WriteString("id", bank.Id);
            writer.WriteString("title", bank.Title);
            WriteGraphMembers(writer, bank.Graph);
            if (bank.Sources is { Count: > 0 })
                WriteSources(writer, bank.Sources);
            if (bank.Routes is { Count: > 0 })
                WriteRoutes(writer, bank.Routes);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static void WriteSources(Utf8JsonWriter writer, IReadOnlyList<ModSource> sources)
    {
        writer.WriteStartArray("sources");
        foreach (ModSource source in sources)
        {
            writer.WriteStartObject();
            writer.WriteString("id", source.Id);
            writer.WriteString("kind", source.Kind.ToString());
            writer.WriteString("title", source.Title);
            switch (source.Kind)
            {
                case ModSourceKind.Lfo:
                    writer.WriteString("shape", source.Shape.ToString());
                    writer.WriteNumber("rateHz", source.RateHz);
                    writer.WriteBoolean("tempoSynced", source.TempoSynced);
                    break;
                case ModSourceKind.Random:
                    writer.WriteString("random", source.Random.ToString());
                    writer.WriteNumber("rateHz", source.RateHz);
                    writer.WriteBoolean("tempoSynced", source.TempoSynced);
                    writer.WriteNumber("seed", source.Seed);
                    break;
                case ModSourceKind.Audio:
                    writer.WriteNumber("band", source.Band);
                    writer.WriteNumber("threshold", source.Threshold);
                    writer.WriteNumber("attackMs", source.AttackMs);
                    writer.WriteNumber("releaseMs", source.ReleaseMs);
                    writer.WriteBoolean("triggerOnly", source.TriggerOnly);
                    break;
                case ModSourceKind.Midi:
                    writer.WriteNumber("midiChannel", source.MidiChannel);
                    writer.WriteNumber("midiController", source.MidiController);
                    writer.WriteString("midi", source.Midi.ToString());
                    break;
            }
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static void WriteRoutes(Utf8JsonWriter writer, IReadOnlyList<ModRoute> routes)
    {
        writer.WriteStartArray("routes");
        foreach (ModRoute route in routes)
        {
            writer.WriteStartObject();
            writer.WriteString("sourceId", route.SourceId);
            writer.WriteString("target", route.TargetAddress);
            writer.WriteNumber("component", route.Component);
            writer.WriteNumber("depth", route.Depth);
            writer.WriteNumber("rangeMin", route.RangeMin);
            writer.WriteNumber("rangeMax", route.RangeMax);
            writer.WriteString("curve", route.Curve.ToString());
            writer.WriteBoolean("bipolar", route.Bipolar);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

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

        if (node.Assets is { Count: > 0 })
        {
            writer.WriteStartObject("assets");
            foreach (KeyValuePair<string, string> asset in node.Assets.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                if (string.IsNullOrEmpty(asset.Value))
                    continue;
                writer.WriteString(asset.Key, asset.Value);
            }

            writer.WriteEndObject();
        }

        if (node.ExposedParams is { Count: > 0 } exposed)
        {
            writer.WriteStartArray("exposedParams");
            for (int i = 0; i < exposed.Count; i++)
                writer.WriteStringValue(exposed[i]);
            writer.WriteEndArray();
        }

        if (node.Gradients is { Count: > 0 })
        {
            writer.WriteStartObject("gradients");
            foreach (KeyValuePair<string, GradientValue> entry in node.Gradients.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                writer.WriteStartObject(entry.Key);
                writer.WriteBoolean("step", entry.Value.StepInterpolation);
                writer.WriteStartArray("stops");
                foreach (GradientStop stop in entry.Value.Stops)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("pos", stop.Position);
                    writer.WriteStartArray("color");
                    writer.WriteNumberValue(stop.R);
                    writer.WriteNumberValue(stop.G);
                    writer.WriteNumberValue(stop.B);
                    writer.WriteNumberValue(stop.A);
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }

        if (node.Custom is { } custom)
        {
            writer.WriteStartObject("custom");
            writer.WriteString("code", custom.Code);
            writer.WriteString("input", custom.InputName);
            writer.WriteStartArray("args");
            foreach (CustomArg arg in custom.Args)
            {
                writer.WriteStartObject();
                writer.WriteString("name", arg.Name);
                writer.WriteNumber("default", arg.Default);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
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
        NodeKind.ControlSource => "control_source",
        NodeKind.ControlProcessor => "control_processor",
        NodeKind.Reroute => "reroute",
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

        if (Matches(text, "control_source") || Matches(text, "controlsource"))
        {
            kind = NodeKind.ControlSource;
            return true;
        }

        if (Matches(text, "control_processor") || Matches(text, "controlprocessor"))
        {
            kind = NodeKind.ControlProcessor;
            return true;
        }

        if (Matches(text, "reroute"))
        {
            kind = NodeKind.Reroute;
            return true;
        }

        kind = default;
        return false;

        static bool Matches(string value, string name)
            => string.Equals(value, name, StringComparison.OrdinalIgnoreCase);
    }
}
