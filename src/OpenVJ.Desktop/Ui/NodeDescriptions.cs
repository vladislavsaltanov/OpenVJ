using OpenVJ.Core.Scene;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// One-line explanations for the node kinds that have no catalog declaration of their own, next to
/// <see cref="NodeLabels"/>. Catalog effects carry <c>IEffect.Description</c> and control nodes carry
/// <c>ControlNodeDescriptor.Description</c>; <see cref="NodeKind.Source"/>, <see cref="NodeKind.Output"/> and
/// <see cref="NodeKind.Reroute"/> are engine concepts, so their text lives here.
/// </summary>
public static class NodeDescriptions
{
    private const string CameraSource = "Камера: источник кадра для всей цепочки. Отдаёт картинку и звук устройства.";
    private const string FileSource = "Видеофайл: источник кадра из файла. Звук файла можно забрать отдельным кабелем.";
    private const string Output = "Выход: сюда приходит итоговая картинка, а в левый вход «Аудио» — звук для записи. Здесь же задаются разрешение, частота кадров и монитор.";
    private const string Reroute = "Точка перегиба: разводит кабели, не меняя сигнал. Удалите её — связь сохранится.";

    /// <summary>
    /// [Query] Explanation for one node; <paramref name="effectDescription"/> resolves catalog effect text.
    /// Empty means "this node kind declares no text".
    /// </summary>
    public static string For(SceneNode node, Func<string, string?> effectDescription)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(effectDescription);

        if (node.Kind == NodeKind.Source)
            return node.EffectId.StartsWith("src.file:", StringComparison.Ordinal) ? FileSource : CameraSource;

        if (node.Kind == NodeKind.Output)
            return Output;

        if (node.Kind == NodeKind.Reroute)
            return Reroute;

        if (node.Kind.IsControl() && ControlNodeCatalog.TryGet(node.EffectId, out ControlNodeDescriptor? control))
            return control.Description;

        return effectDescription(node.EffectId) ?? string.Empty;
    }
}
