using OpenVJ.Core.Scene;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Canvas captions. The reference scene is the mockup DAG, and the mockup names those nodes by role ("Glitch",
/// "Cut out", "Smear") rather than by catalog title ("RGB Shift", "Cut Out", "Trails"), so the reference ids keep a
/// label table. Every other node falls back to its effect title, which is what a "+"-added effect shows.
/// </summary>
public static class NodeLabels
{
    // ponytail: a per-node display name belongs on SceneNode; until the scene schema gains one field, the
    // reference ids carry the table the mockup draws.
    private static readonly Dictionary<string, string> ReferenceLabels = new(StringComparer.Ordinal)
    {
        ["n_cam1"] = "Камера 1",
        ["n_bg"] = "Фон камера",
        ["n_glitch"] = "Glitch",
        ["n_cutout"] = "Cut out",
        ["n_merge"] = "Объединение",
        ["n_smear"] = "Smear",
        ["n_out"] = "Выход 1",
    };

    private static readonly Dictionary<string, string> SourceLabels = new(StringComparer.Ordinal)
    {
        ["src.camera.1"] = "Камера 1",
        ["src.camera.bg"] = "Фон камера",
    };

    /// <summary>[Query] Caption for one node; <paramref name="effectTitle"/> resolves catalog titles.</summary>
    public static string For(SceneNode node, Func<string, string?> effectTitle)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(effectTitle);

        if (node.Kind == NodeKind.Source && node.EffectId.StartsWith("src.file:", StringComparison.Ordinal))
            return "Видео";

        if (ReferenceLabels.TryGetValue(node.InstanceId, out string? known))
            return known;

        if (node.Kind.IsControl() && ControlNodeCatalog.TryGet(node.EffectId, out ControlNodeDescriptor? control))
            return control.Title;

        return node.Kind switch
        {
            NodeKind.Source => SourceLabels.TryGetValue(node.EffectId, out string? source) ? source : node.EffectId,
            NodeKind.Merge => "Объединение",
            NodeKind.Output => "Выход",
            NodeKind.Reroute => "Reroute",
            _ => effectTitle(node.EffectId) ?? node.EffectId,
        };
    }
}
