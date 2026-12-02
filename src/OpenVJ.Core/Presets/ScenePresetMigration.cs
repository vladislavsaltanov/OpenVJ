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
