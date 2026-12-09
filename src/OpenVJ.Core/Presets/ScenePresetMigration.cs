using OpenVJ.Core.Modulation;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Core.Presets;

/// <summary>
/// Lossless migration from <c>scene/2</c> (<see cref="ModSource"/>/<see cref="ModRoute"/> tables) to <c>scene/3</c>
/// modular control nodes and <see cref="ControlEdge"/>s inside <see cref="SceneGraph"/> (TZ §2.4, §7.4).
/// </summary>
public static class ScenePresetMigration
{
    /// <summary>
    /// [Query] Converts legacy <paramref name="sources"/> and <paramref name="routes"/> into control-domain nodes and
    /// <see cref="ControlEdge"/>s appended onto <paramref name="graph"/>. Returns <paramref name="graph"/> unchanged
    /// when both collections are empty.
    /// </summary>
    public static SceneGraph MigrateV2ToV3(
        SceneGraph graph,
        IReadOnlyList<ModSource>? sources,
        IReadOnlyList<ModRoute>? routes)
    {
        ArgumentNullException.ThrowIfNull(graph);

        bool hasSources = sources is { Count: > 0 };
        bool hasRoutes = routes is { Count: > 0 };
        if (!hasSources && !hasRoutes)
            return graph;

        List<SceneNode> nodes = new(graph.Nodes.Count + (sources?.Count ?? 0));
        nodes.AddRange(graph.Nodes);

        HashSet<string> usedIds = new(nodes.Count, StringComparer.Ordinal);
        Dictionary<string, NodeKind> kindById = new(nodes.Count, StringComparer.Ordinal);
        for (int i = 0; i < nodes.Count; i++)
        {
            usedIds.Add(nodes[i].InstanceId);
            kindById[nodes[i].InstanceId] = nodes[i].Kind;
        }

        Dictionary<string, (string InstanceId, string OutPortId)> migratedSources = new(StringComparer.Ordinal);
        if (hasSources)
        {
            for (int i = 0; i < sources!.Count; i++)
            {
                ModSource source = sources[i];
                if (source is null || string.IsNullOrEmpty(source.Id))
                    continue;

                string instanceId = UniqueId("ctrl_" + source.Id, usedIds);
                (SceneNode node, string outPort) = ConvertSource(source, instanceId);
                nodes.Add(node);
                kindById[instanceId] = node.Kind;
                migratedSources[source.Id] = (instanceId, outPort);
            }
        }

        List<ControlEdge> controlEdges = new(graph.ControlEdges.Count + (routes?.Count ?? 0));
        controlEdges.AddRange(graph.ControlEdges);

        if (hasRoutes)
        {
            for (int i = 0; i < routes!.Count; i++)
            {
                ModRoute route = routes[i];
                if (route is null || string.IsNullOrEmpty(route.SourceId) || string.IsNullOrEmpty(route.TargetAddress))
                    continue;
                if (!migratedSources.TryGetValue(route.SourceId, out (string InstanceId, string OutPortId) src))
                    continue;

                int slash = route.TargetAddress.IndexOf('/');
                if (slash <= 0 || slash == route.TargetAddress.Length - 1)
                    continue;

                string targetId = route.TargetAddress[..slash];
                string paramId = route.TargetAddress[(slash + 1)..];
                if (!kindById.TryGetValue(targetId, out NodeKind targetKind)
                    || targetKind is NodeKind.Source or NodeKind.Output)
                {
                    continue; // drop dangling or non-modulatable legacy targets cleanly
                }

                controlEdges.Add(new ControlEdge(
                    src.InstanceId,
                    src.OutPortId,
                    targetId,
                    paramId,
                    route.Component,
                    Amount: route.Depth,
                    Offset: 0f,
                    RangeMin: route.RangeMin,
                    RangeMax: route.RangeMax,
                    Curve: route.Curve,
                    Bipolar: route.Bipolar,
                    Bypass: false));
            }
        }

        return SceneGraph.Create(nodes, graph.Edges, controlEdges);
    }

    // Legacy fx.image_math operation index -> per-operation node id (index order is the old mathOp enum order).
    private static readonly string[] LegacyImageMathIds =
    [
        "fx.math_add", "fx.math_subtract", "fx.math_multiply", "fx.math_divide", "fx.math_min",
        "fx.math_max", "fx.math_absdiff", "fx.math_power", "fx.math_step", "fx.math_modulo",
    ];

    /// <summary>
    /// [Query] Rewrites pre-split math nodes on load. Legacy <c>fx.image_math</c> (one node with a <c>mathOp</c>
    /// mode enum) becomes the per-operation <c>fx.math_*</c> node for that enum. The former color
    /// <c>valueB</c> (a float4 in presets) becomes the scalar the per-operation nodes take now — its red
    /// channel, which for the grays users actually picked is the value they saw. Legacy
    /// <c>fx.math_smoothstep</c> (<c>edge0</c> lower edge + color <c>valueB</c> upper edge + a B texture port)
    /// becomes the Unity three-input form (In / Edge1 / Edge2): <c>edge0</c> and the scalar from the old
    /// color <c>valueB</c> become the unwired-port fallbacks <c>edge1</c>/<c>edge2</c>, and an edge wired into
    /// the old B port (1) is remapped to the Edge2 port (2). Applied to every schema version on load.
    /// </summary>
    public static (SceneNode[] Nodes, SceneEdge[] Edges) RewriteLegacyMathNodes(SceneNode[] nodes, SceneEdge[] edges)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(edges);

        List<SceneNode>? rewritten = null;
        HashSet<string>? smoothstepIds = null;
        for (int i = 0; i < nodes.Length; i++)
        {
            SceneNode node = nodes[i];
            SceneNode? migrated = node.Kind == NodeKind.Effect ? MigrateMathNode(node, ref smoothstepIds) : null;
            if (migrated is null)
            {
                rewritten?.Add(node);
                continue;
            }

            if (rewritten is null)
            {
                rewritten = new List<SceneNode>(nodes.Length);
                for (int j = 0; j < i; j++)
                    rewritten.Add(nodes[j]);
            }
            rewritten.Add(migrated);
        }

        SceneNode[] resultNodes = rewritten is null ? nodes : [.. rewritten];
        if (smoothstepIds is null)
            return (resultNodes, edges);

        // Old smoothstep port 1 was the B texture = upper edge; in the Unity form that is port 2 (Edge2).
        List<SceneEdge>? remapped = null;
        for (int i = 0; i < edges.Length; i++)
        {
            SceneEdge edge = edges[i];
            if (edge.ToPort == 1 && smoothstepIds.Contains(edge.ToInstanceId))
            {
                remapped ??= new List<SceneEdge>(edges.Length);
                for (int j = 0; j < i; j++)
                    remapped.Add(edges[j]);
                remapped.Add(edge with { ToPort = 2 });
                continue;
            }
            remapped?.Add(edge);
        }
        return (resultNodes, remapped is null ? edges : [.. remapped]);
    }

    private static SceneNode? MigrateMathNode(SceneNode node, ref HashSet<string>? smoothstepIds)
    {
        if (string.Equals(node.EffectId, "fx.image_math", StringComparison.Ordinal))
        {
            int op = 0;
            if (node.Params.TryGetValue("mathOp", out ParamValue mathOp))
                op = Math.Clamp((int)MathF.Round(mathOp.X), 0, LegacyImageMathIds.Length - 1);

            Dictionary<string, ParamValue> parameters = CopyParamsWithoutMathOp(node, scalarValueB: true);
            return node with
            {
                EffectId = LegacyImageMathIds[op],
                Params = parameters,
                ExposedParams = FilterExposed(node.ExposedParams, static id => string.Equals(id, "mathOp", StringComparison.Ordinal) ? null : id),
            };
        }

        if (string.Equals(node.EffectId, "fx.math_smoothstep", StringComparison.Ordinal))
        {
            // Pre-Unity form only: params still carry edge0/valueB (a B-port edge is remapped by the caller
            // via the smoothstepIds set). Already-migrated nodes have edge1/edge2 and no edge0/valueB.
            bool legacyShape = node.Params.ContainsKey("edge0") || node.Params.ContainsKey("valueB");
            (smoothstepIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(node.InstanceId);
            if (!legacyShape)
                return null;

            Dictionary<string, ParamValue> parameters = new(node.Params.Count, StringComparer.Ordinal);
            foreach ((string id, ParamValue value) in node.Params)
            {
                if (string.Equals(id, "edge0", StringComparison.Ordinal))
                    parameters["edge1"] = value;
                else if (string.Equals(id, "valueB", StringComparison.Ordinal))
                    parameters["edge2"] = ParamValue.Of(value.X);
                else
                    parameters[id] = value;
            }

            return node with
            {
                Params = parameters,
                ExposedParams = FilterExposed(node.ExposedParams, static id => string.Equals(id, "edge0", StringComparison.Ordinal) ? "edge1"
                    : string.Equals(id, "valueB", StringComparison.Ordinal) ? "edge2" : id),
            };
        }

        if (IsBinaryMathNode(node.EffectId))
        {
            if (!node.Params.TryGetValue("valueB", out ParamValue valueB) || !IsColorShaped(valueB))
                return null;
            Dictionary<string, ParamValue> parameters = new(node.Params);
            parameters["valueB"] = ParamValue.Of(valueB.X);
            return node with { Params = parameters };
        }

        return null;
    }

    private static bool IsBinaryMathNode(string effectId)
    {
        for (int i = 0; i < LegacyImageMathIds.Length; i++)
        {
            if (string.Equals(effectId, LegacyImageMathIds[i], StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    // A color value serializes as a 4-array (r,g,b,a) and reads back with non-zero Y/Z/W;
    // a scalar float serializes as a bare number (x,0,0,0). Black-with-alpha (0,0,0,1) still converts via W.
    private static bool IsColorShaped(ParamValue value) => value.Y != 0f || value.Z != 0f || value.W != 0f;

    private static Dictionary<string, ParamValue> CopyParamsWithoutMathOp(SceneNode node, bool scalarValueB)
    {
        Dictionary<string, ParamValue> parameters = new(node.Params.Count, StringComparer.Ordinal);
        foreach ((string id, ParamValue value) in node.Params)
        {
            if (string.Equals(id, "mathOp", StringComparison.Ordinal))
                continue;
            parameters[id] = scalarValueB && string.Equals(id, "valueB", StringComparison.Ordinal) && IsColorShaped(value)
                ? ParamValue.Of(value.X)
                : value;
        }
        return parameters;
    }

    private static IReadOnlyList<string>? FilterExposed(IReadOnlyList<string>? exposed, Func<string, string?> map)
    {
        if (exposed is null)
            return null;
        List<string> filtered = new(exposed.Count);
        for (int i = 0; i < exposed.Count; i++)
        {
            string? mapped = map(exposed[i]);
            if (mapped is not null && !filtered.Contains(mapped))
                filtered.Add(mapped);
        }
        return filtered;
    }

    private static (SceneNode Node, string OutPort) ConvertSource(ModSource source, string instanceId)
    {
        Dictionary<string, ParamValue> parameters = new(StringComparer.Ordinal);
        switch (source.Kind)
        {
            case ModSourceKind.Random:
                parameters["mode"] = (float)source.Random;
                parameters["rateHz"] = (float)source.RateHz;
                parameters["tempoSynced"] = source.TempoSynced ? 1f : 0f;
                parameters["seed"] = source.Seed;
                return (new SceneNode(instanceId, NodeKind.ControlSource, ControlNodeCatalog.RandomId, true, parameters),
                    "value");

            case ModSourceKind.Audio:
                parameters["band"] = MapBandGroup(source.Band);
                parameters["threshold"] = source.Threshold;
                parameters["attackMs"] = source.AttackMs;
                parameters["releaseMs"] = source.ReleaseMs;
                return (new SceneNode(instanceId, NodeKind.ControlProcessor, ControlNodeCatalog.AudioReactId, true, parameters),
                    source.TriggerOnly ? "trigger" : "envelope");

            case ModSourceKind.Midi:
                parameters["channel"] = source.MidiChannel;
                parameters["controller"] = source.MidiController;
                parameters["mode"] = (float)source.Midi;
                parameters["softTakeover"] = 1f;
                return (new SceneNode(instanceId, NodeKind.ControlSource, ControlNodeCatalog.MidiInId, true, parameters),
                    source.Midi == MidiMode.NoteGate ? "gate" : "value");

            default:
                parameters["shape"] = (float)source.Shape;
                parameters["rateHz"] = (float)source.RateHz;
                parameters["tempoSynced"] = source.TempoSynced ? 1f : 0f;
                parameters["phase"] = 0f;
                parameters["bipolar"] = 0f;
                return (new SceneNode(instanceId, NodeKind.ControlSource, ControlNodeCatalog.SineId, true, parameters),
                    "value");
        }
    }

    // SpectrumAnalyzer publishes 12 log bands (0..11): map them into the 5 semantic groups (All/Sub/Bass/Mid/High).
    private static float MapBandGroup(int band) => band switch
    {
        0 or 1 => 1f,        // Sub (40-80 Hz)
        >= 2 and <= 4 => 2f, // Bass (80-250 Hz)
        >= 5 and <= 8 => 3f, // Mid (250-2k Hz)
        >= 9 and <= 11 => 4f,// High (2k-16k Hz)
        _ => 0f,             // All
    };

    private static string UniqueId(string candidate, HashSet<string> usedIds)
    {
        if (usedIds.Add(candidate))
            return candidate;

        int suffix = 2;
        while (true)
        {
            string next = $"{candidate}_{suffix}";
            if (usedIds.Add(next))
                return next;
            suffix++;
        }
    }
}
