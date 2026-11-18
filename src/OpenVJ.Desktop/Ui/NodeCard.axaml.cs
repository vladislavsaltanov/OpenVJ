using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// One DAG card. The gear binds a command, the bypass square is a hand-drawn Border (the themed ToggleButton/CheckBox
/// paints the accent colour in :checked, which is not in the monochrome mockup), the body drags the card and the dot
/// on the bottom edge starts a cable.
/// <para>
/// Every pointer position here is taken relative to the card itself: card-local coordinates are pre-transform, so a
/// drag stays exact at any canvas zoom without dividing by a scale factor.
/// </para>
/// </summary>
public sealed partial class NodeCard : UserControl
{
    private Point _grab;

    public NodeCard() => InitializeComponent();

    private NodeCanvasViewModel? Canvas => this.FindAncestorOfType<NodeCanvas>()?.DataContext as NodeCanvasViewModel;

    private NodeViewModel? Node => DataContext as NodeViewModel;

    private void OnBypassPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is NodeViewModel node)
            node.Enabled = !node.Enabled;

        e.Handled = true;
    }

    /// <summary>[Command] Press on the body: select and start dragging, capturing the pointer so the gesture survives
    /// leaving the card.</summary>
    private void OnBodyPressed(object? sender, PointerPressedEventArgs e)
    {
        if (Node is not { } node || Canvas is not { } canvas)
            return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        _grab = e.GetPosition(this);
        canvas.BeginDrag(node, node.X + _grab.X, node.Y + _grab.Y);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    private void OnBodyMoved(object? sender, PointerEventArgs e)
    {
        if (Node is not { } node || Canvas is not { } canvas)
            return;

        Point current = e.GetPosition(this);
        canvas.DragTo(node.X + current.X, node.Y + current.Y);
    }

    private void OnBodyReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left)
            return;

        e.Pointer.Capture(null);
        if (Canvas is { } canvas && Node is { } node)
        {
            // Card-local coordinates are pre-transform, so adding them to the card origin yields the scene point
            // the drop lands on — without dividing by the canvas zoom.
            Point release = e.GetPosition(this);
            canvas.EndDrag(node.X + release.X, node.Y + release.Y);
        }

        e.Handled = true;
    }

    /// <summary>[Command] Press on the output dot starts a cable instead of a card drag.</summary>
    private void OnOutputDotPressed(object? sender, PointerPressedEventArgs e)
    {
        if (Node is not { } node || Canvas is not { } canvas)
            return;

        canvas.BeginCable(node);
        e.Pointer.Capture(null); // the canvas tracks the drag, so the release lands on the consumer card
        e.Handled = true;
    }
}
