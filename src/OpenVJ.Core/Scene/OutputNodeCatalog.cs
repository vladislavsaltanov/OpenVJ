using OpenVJ.Plugin.Contract;

namespace OpenVJ.Core.Scene;

/// <summary>
/// Declarations and parsing for the Output node's settings. The Output node is not an effect: the scheduler never
/// instantiates it, so its params are read straight from the graph by the shell's output stage. Settings live on
/// the node, therefore every bank carries its own output configuration and the preset serializer persists it with
/// the rest of the node params.
/// </summary>
public static class OutputNodeCatalog
{
    public const string EffectId = "core.output";
    public const string ResolutionParamId = "resolution";
    public const string FpsParamId = "fps";
    public const string MonitorParamId = "monitor";
    public const string AudioParamId = "audio";

    /// <summary>Resolution choices; index 0 follows the viewport.</summary>
    public static readonly string[] ResolutionLabels = ["Auto", "720p", "1080p", "1440p", "2160p"];

    /// <summary>Frame-rate choices; index 0 follows the display refresh.</summary>
    public static readonly string[] FpsLabels = ["Auto", "30", "60", "120"];

    /// <summary>Monitor choices; index 0 is off, index N is 1-based display N (the shell's Screens.All order).</summary>
    public static readonly string[] MonitorLabels = ["Off", "1", "2", "3", "4", "5", "6", "7", "8"];

    private static readonly EffectParam[] DeclaredParams =
    [
        new(ResolutionParamId, ParamType.Enum, "Resolution", 0f, 0f, ResolutionLabels.Length - 1, 1f,
            Description: "Разрешение рендера графа: Auto берёт размер вьюпорта."),
        new(FpsParamId, ParamType.Enum, "Frame Rate", 0f, 0f, FpsLabels.Length - 1, 1f,
            Description: "Частота кадров: Auto следует за частотой дисплея; 30/60/120 ограничивают рендер сверху (60 — кап на 144/240 Гц мониторах)."),
        new(MonitorParamId, ParamType.Enum, "Monitor", 0f, 0f, MonitorLabels.Length - 1, 1f,
            Description: "На какой монитор выводить картинку; Off — только запись и превью."),
        new(AudioParamId, ParamType.Toggle, "Звук на выход", true,
            Description: "Писать ли звук в запись и отдавать его на выход."),
    ];

    /// <summary>[Query] True when an output node is enabled and its output-audio toggle allows sound (default true for legacy scene/3 presets).</summary>
    public static bool IsAudioEnabled(SceneNode outputNode)
    {
        ArgumentNullException.ThrowIfNull(outputNode);
        if (!outputNode.Enabled)
            return false;
        if (outputNode.Params is null || !outputNode.Params.TryGetValue(AudioParamId, out ParamValue stored)
            || !float.IsFinite(stored.X))
        {
            return true;
        }

        return stored.X >= 0.5f;
    }

    private static readonly Dictionary<string, string[]> Labels = new(StringComparer.Ordinal)
    {
        [ResolutionParamId] = ResolutionLabels,
        [FpsParamId] = FpsLabels,
        [MonitorParamId] = MonitorLabels,
    };

    /// <summary>[Query] Inspector declarations for the Output node's settings popover.</summary>
    public static IReadOnlyList<EffectParam> Params => DeclaredParams;

    /// <summary>[Query] Enum labels the inspector shows instead of the raw indices.</summary>
    public static IReadOnlyDictionary<string, string[]> EnumLabels => Labels;

    /// <summary>[Query] Reads the settings from the graph's Output node; defaults when it is absent or malformed.</summary>
    public static OutputSettings Read(SceneGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);

        for (int i = 0; i < graph.Nodes.Count; i++)
        {
            SceneNode node = graph.Nodes[i];
            if (node.Kind != NodeKind.Output)
                continue;

            return new OutputSettings(
                ReadIndex(node.Params, ResolutionParamId, ResolutionLabels.Length),
                ReadIndex(node.Params, FpsParamId, FpsLabels.Length),
                ReadIndex(node.Params, MonitorParamId, MonitorLabels.Length));
        }

        return OutputSettings.Default;
    }

    private static int ReadIndex(IReadOnlyDictionary<string, ParamValue>? parameters, string id, int count)
    {
        if (parameters is null || !parameters.TryGetValue(id, out ParamValue stored) || !float.IsFinite(stored.X))
            return 0;

        return Math.Clamp((int)MathF.Round(stored.X), 0, count - 1);
    }
}

/// <summary>
/// Output-node choices as stored in a bank's graph: index 0 means "auto" for both output axes and "off" for the
/// monitor.
/// </summary>
public readonly record struct OutputSettings(int ResolutionIndex, int FpsIndex, int MonitorIndex = 0)
{
    public static OutputSettings Default => new(0, 0, 0);

    /// <summary>Requested frame rate, or 0 for "follow the display".</summary>
    public int FpsOrZero => FpsIndex switch
    {
        1 => 30,
        2 => 60,
        3 => 120,
        _ => 0,
    };

    /// <summary>[Query] Pixel size the graph renders at; Auto adopts the viewport size.</summary>
    public (int Width, int Height) Resolve(int viewportWidth, int viewportHeight) => ResolutionIndex switch
    {
        1 => (1280, 720),
        2 => (1920, 1080),
        3 => (2560, 1440),
        4 => (3840, 2160),
        _ => (Math.Max(1, viewportWidth), Math.Max(1, viewportHeight)),
    };
}
