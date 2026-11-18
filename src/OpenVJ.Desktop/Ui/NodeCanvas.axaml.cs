using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Canvas gestures (spec §11.2). Everything geometric is computed relative to <c>Surface</c> — the transformed grid —
/// so scene coordinates stay correct at any zoom, and pointer positions inside a card are already pre-transform.
/// <para>
/// Cable drags are tracked here rather than captured per card: an uncaptured release lands on whatever is under the
/// pointer, which is exactly how the consumer is identified without a hit-test of our own.
/// </para>
/// </summary>
public sealed partial class NodeCanvas : UserControl
{
    /// <summary>Data payload of a palette drag: the effect id travels as text so no type is shared across controls.</summary>
    public const string EffectDragFormat = "openvj.effect-id";

    /// <summary>
    /// The transformed grid every gesture measures in. Resolved through the name scope instead of the generated field:
    /// one lookup, cached for the life of the control, and the code does not depend on XAML code generation.
    /// </summary>
    private Grid SurfaceGrid => _surface ??= this.FindControl<Grid>("Surface")
        ?? throw new InvalidOperationException("The canvas XAML lost its Surface grid.");

    private Grid? _surface;

    public NodeCanvas() => InitializeComponent();

    private NodeCanvasViewModel? Model => DataContext as NodeCanvasViewModel;

    /// <summary>[Command] Ctrl+wheel zooms around the cursor; without Ctrl the ScrollViewer keeps the wheel.</summary>
    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        NodeCanvasViewModel? model = Model;
        if (model is null || !e.KeyModifiers.HasFlag(KeyModifiers.Control))
            return;

        model.SetZoom(model.Zoom * (e.Delta.Y > 0 ? 1.1 : 1 / 1.1));
        e.Handled = true;
    }

    /// <summary>[Command] A press on empty canvas clears the selection; a press on a card is the card's business.</summary>
    private void OnSurfacePressed(object? sender, PointerPressedEventArgs e)
    {
        if (CardOf(e.Source) is not null)
            return;

        Model?.Select(null);
    }

    /// <summary>[Command] Follows the cable head while it is being dragged; red means the drop would close a cycle.</summary>
    private void OnSurfaceMoved(object? sender, PointerEventArgs e)
    {
        NodeCanvasViewModel? model = Model;
        if (model?.PendingEdge is null)
            return;

        Point point = e.GetPosition(SurfaceGrid);
        model.DragCable(point.X, point.Y, CardOf(e.Source)?.DataContext as NodeViewModel);
    }

    /// <summary>[Command] Completes or cancels a cable drag on release.</summary>
    private void OnSurfaceReleased(object? sender, PointerReleasedEventArgs e)
    {
        NodeCanvasViewModel? model = Model;
        if (model?.PendingEdge is null)
            return;

        NodeCard? card = CardOf(e.Source);
        NodeViewModel? consumer = card?.DataContext as NodeViewModel;
        int port = consumer is null ? -1 : model.NextFreePort(consumer);
        if (consumer is null || port < 0)
        {
            model.CancelCable();
            return;
        }

        model.CompleteCable(consumer, port);
    }

    /// <summary>[Command] Delete removes the selected card and its cables (spec §11.2 editing).</summary>
    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || Model?.DeleteSelected() != true)
            return;

        e.Handled = true;
    }

    /// <summary>[Command] Palette drag over the canvas: accept it, the effect is inserted on release.</summary>
    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.Text) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    /// <summary>
    /// [Command] Drop of a palette effect: on a cable it splits the cable (the chain gesture), anywhere else it falls
    /// back to the same insertion the "+" button performs, so a drop always does something sensible.
    /// </summary>
    private void OnDrop(object? sender, DragEventArgs e)
    {
        NodeCanvasViewModel? model = Model;
        if (model is null || e.DataTransfer.TryGetText() is not { Length: > 0 } effectId)
            return;

        IEffect? effect = model.EffectById(effectId);
        if (effect is null)
            return;

        Point point = e.GetPosition(SurfaceGrid);
        if (!model.DropEffectOnEdge(effect, point.X, point.Y))
            model.AddEffect(effect);

        e.Handled = true;
    }

    /// <summary>[Query] Nearest <see cref="NodeCard"/> in the visual tree of an event source.</summary>
    private static NodeCard? CardOf(object? source)
    {
        Visual? visual = source as Visual;
        while (visual is not null)
        {
            if (visual is NodeCard card)
                return card;
            visual = visual.GetVisualParent();
        }

        return null;
    }
}
