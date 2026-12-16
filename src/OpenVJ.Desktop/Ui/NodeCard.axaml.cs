using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using OpenVJ.Core.Scene;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// One DAG card. The gear binds a command, the bypass square is a hand-drawn Border (the themed ToggleButton/CheckBox
/// paints the accent colour in :checked, which is not in the monochrome mockup), the body selects/drags the card and
/// the dot on the bottom edge starts a cable.
/// <para>
/// Dragging requires an active left-button press captured on <c>CardBody</c> itself and measures motion in the parent
/// canvas <c>Surface</c> so card relocation never feeds back into pointer coordinates or gets stuck on hover.
/// </para>
/// </summary>
public sealed partial class NodeCard : UserControl
{
    private const double DragThresholdPx = 3.0;

    private Border CardBodyElement => _cardBody ??= this.FindControl<Border>("CardBody")
        ?? throw new InvalidOperationException("NodeCard XAML lost CardBody.");

    private Border RerouteBodyElement => _rerouteBody ??= this.FindControl<Border>("RerouteBody")
        ?? throw new InvalidOperationException("NodeCard XAML lost RerouteBody.");

    private Border DragBodyElement => Node?.IsReroute == true ? RerouteBodyElement : CardBodyElement;

    private Border? _cardBody;
    private Border? _rerouteBody;
    private PropertyChangedEventHandler? _previewInvalidation;
    private NodeViewModel? _invalidationNode;
    private IPointer? _capturedPointer;
    private Point _pressScreenPos;
    private Point _pressScenePos;
    private bool _pressed;
    private bool _dragStarted;

    public NodeCard()
    {
        InitializeComponent();
        PointerEntered += (_, _) => Canvas?.SetHoveredNode(Node);
        PointerExited += (_, _) =>
        {
            if (Canvas is { } canvas && ReferenceEquals(canvas.HoveredNode, Node))
                canvas.SetHoveredNode(null);
        };
        DetachedFromVisualTree += (_, _) => CancelLocalDrag();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += OnDataContextChanged;
    }

    // The thumbnail Image must repaint on every bitmap copy; mutating the same WriteableBitmap instance
    // does not invalidate it on its own (see PreviewBitmap.AttachInvalidation).
    private void OnLoaded(object? sender, RoutedEventArgs e) => AttachPreviewInvalidation();

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        DetachPreviewInvalidation();
        AttachPreviewInvalidation();
    }

    private void OnUnloaded(object? sender, RoutedEventArgs e) => DetachPreviewInvalidation();

    private void AttachPreviewInvalidation()
    {
        if (_invalidationNode is not null)
            return;

        if (Node is { } node && this.FindControl<Image>("PreviewImage") is { } image)
        {
            _invalidationNode = node;
            _previewInvalidation = PreviewBitmap.AttachInvalidation(image, node, nameof(NodeViewModel.Preview));
        }
    }

    private void DetachPreviewInvalidation()
    {
        if (_previewInvalidation is not null && _invalidationNode is not null)
            _invalidationNode.PropertyChanged -= _previewInvalidation;
        _previewInvalidation = null;
        _invalidationNode = null;
    }

    private NodeCanvas? CanvasControl => this.FindAncestorOfType<NodeCanvas>();

    private NodeCanvasViewModel? Canvas => CanvasControl?.DataContext as NodeCanvasViewModel;

    private NodeViewModel? Node => DataContext as NodeViewModel;

    private void OnBypassPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is NodeViewModel node)
            node.Enabled = !node.Enabled;

        e.Handled = true;
    }

    /// <summary>[Command] Press on the body: RMB opens node menu (Inspect/Bypass/Delete), LMB selects and arms drag.</summary>
    private void OnBodyPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled || IsInteractiveChild(e.Source))
            return;
        if (Node is not { } node || CanvasControl is not { } canvasControl || Canvas is not { } canvas)
            return;

        PointerPointProperties props = e.GetCurrentPoint(DragBodyElement).Properties;
        if (props.IsRightButtonPressed)
        {
            canvasControl.SurfaceElement.Focus();
            canvas.Select(node);
            OpenNodeContextMenu(node, canvas);
            e.Handled = true;
            return;
        }

        if (!props.IsLeftButtonPressed)
            return;

        canvasControl.SurfaceElement.Focus();
        canvas.Select(node);

        if (e.ClickCount == 2 && node.CanInspect)
        {
            node.EditParamsCommand.Execute(null);
            e.Handled = true;
            return;
        }

        _pressed = true;
        _dragStarted = false;
        _capturedPointer = e.Pointer;
        _pressScreenPos = e.GetPosition(canvasControl);
        _pressScenePos = canvasControl.ScenePositionOf(e);
        e.Pointer.Capture(DragBodyElement);
        e.Handled = true;
    }

    private void OnBodyMoved(object? sender, PointerEventArgs e)
    {
        // Strict guard: never move a node on hover or after the left mouse button was released outside capture.
        if (!_pressed || !ReferenceEquals(e.Pointer, _capturedPointer))
            return;
        if (Node is not { } node || CanvasControl is not { } canvasControl || Canvas is not { } canvas)
        {
            CancelLocalDrag();
            return;
        }

        if (!e.GetCurrentPoint(DragBodyElement).Properties.IsLeftButtonPressed)
        {
            FinishDrag(canvasControl, canvas, e);
            return;
        }

        Point scenePos = canvasControl.ScenePositionOf(e);
        if (!_dragStarted)
        {
            Point screenPos = e.GetPosition(canvasControl);
            double dx = screenPos.X - _pressScreenPos.X;
            double dy = screenPos.Y - _pressScreenPos.Y;
            if ((dx * dx) + (dy * dy) < DragThresholdPx * DragThresholdPx)
                return;

            _dragStarted = true;
            canvas.BeginDrag(node, _pressScenePos.X, _pressScenePos.Y);
        }

        canvas.DragTo(scenePos.X, scenePos.Y);
        canvasControl.TrackCardDragPointer(e);
        e.Handled = true;
    }

    private void OnBodyReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_pressed || e.InitialPressMouseButton != MouseButton.Left)
            return;
        if (!ReferenceEquals(e.Pointer, _capturedPointer))
            return;

        if (CanvasControl is { } canvasControl && Canvas is { } canvas)
            FinishDrag(canvasControl, canvas, e);
        else
            CancelLocalDrag();

        e.Handled = true;
    }

    private void OnBodyCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_pressed)
            CancelLocalDrag();
    }

    private void FinishDrag(NodeCanvas canvasControl, NodeCanvasViewModel canvas, PointerEventArgs e)
    {
        bool wasDragging = _dragStarted;
        Point scenePos = canvasControl.ScenePositionOf(e);
        IPointer? pointer = _capturedPointer;

        _pressed = false;
        _dragStarted = false;
        _capturedPointer = null;

        if (pointer is not null && (ReferenceEquals(pointer.Captured, CardBodyElement) || ReferenceEquals(pointer.Captured, RerouteBodyElement)))
            pointer.Capture(null);

        if (wasDragging)
            canvas.EndDrag(scenePos.X, scenePos.Y);
    }

    private void CancelLocalDrag()
    {
        bool wasDragging = _dragStarted;
        IPointer? pointer = _capturedPointer;

        _pressed = false;
        _dragStarted = false;
        _capturedPointer = null;

        if (pointer is not null && (ReferenceEquals(pointer.Captured, CardBodyElement) || ReferenceEquals(pointer.Captured, RerouteBodyElement)))
            pointer.Capture(null);

        if (wasDragging)
            Canvas?.CancelDrag();
    }

    /// <summary>[Query] True when an event started on a nested button, bypass box, or port socket inside the card.</summary>
    private static bool IsInteractiveChild(object? source)
    {
        Visual? visual = source as Visual;
        while (visual is not null)
        {
            if (visual is Button)
                return true;
            if (visual is Border border && (border.Classes.Contains("bypass")
                || border.Classes.Contains("portSocket")
                || border.Classes.Contains("ctrlSocket")))
                return true;
            if (visual is NodeCard)
                return false;
            visual = visual.GetVisualParent();
        }

        return false;
    }

    /// <summary>[Query] Returns the explicit input port index (0..3) when a pointer sits on an input pin socket.</summary>
    internal static int? InputPortOf(object? source)
    {
        Visual? visual = source as Visual;
        while (visual is not null)
        {
            if (visual is Border border
                && border.Classes.Contains("portSocket")
                && border.Tag is string tag
                && int.TryParse(tag, out int port))
            {
                return port;
            }

            if (visual is NodeCard)
                return null;
            visual = visual.GetVisualParent();
        }

        return null;
    }

    /// <summary>[Query] Returns the control input pin descriptor when a pointer sits on a left-edge control socket.</summary>
    internal static ControlPortPin? ControlInputPinOf(object? source)
    {
        Visual? visual = source as Visual;
        while (visual is not null)
        {
            if (visual is Border border
                && border.Classes.Contains("ctrlSocket")
                && border.Tag is ControlPortPin pin)
            {
                return pin;
            }

            if (visual is NodeCard)
                return null;
            visual = visual.GetVisualParent();
        }

        return null;
    }

    private void OpenNodeContextMenu(NodeViewModel node, NodeCanvasViewModel canvas)
    {
        MenuFlyout flyout = new();

        if (node.CanInspect)
        {
            MenuItem inspect = new() { Header = node.Kind == NodeKind.Source ? "Источник..." : "Параметры..." };
            inspect.Click += (_, _) => node.EditParamsCommand.Execute(null);
            flyout.Items.Add(inspect);
        }

        if (!node.IsReroute)
        {
            MenuItem bypass = new() { Header = node.Enabled ? "Отключить (Bypass)" : "Включить" };
            bypass.Click += (_, _) => node.Enabled = !node.Enabled;
            flyout.Items.Add(bypass);
        }

        if (node.CanViewportMute)
        {
            MenuItem mute = new() { Header = node.IsViewportMuted ? "Включить звук во вьюпорте" : "Мьют во вьюпорте" };
            mute.Click += (_, _) => node.IsViewportMuted = !node.IsViewportMuted;
            flyout.Items.Add(mute);
        }

        if (flyout.Items.Count > 0)
            flyout.Items.Add(new Separator());

        MenuItem delete = new() { Header = node.IsReroute ? "Удалить точку (Del)" : "Удалить ноду (Del)" };
        delete.Click += (_, _) => canvas.RemoveNodeById(node.InstanceId);
        flyout.Items.Add(delete);

        flyout.ShowAt(DragBodyElement, showAtPointer: true);
    }

    /// <summary>[Command] Press on the output dot starts a cable instead of a card drag.</summary>
    private void OnOutputDotPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        if (Node is not { } node || Canvas is not { } canvas)
            return;

        canvas.BeginCable(node);
        e.Pointer.Capture(null); // the canvas tracks the drag, so the release lands on the consumer card
        e.Handled = true;
    }

    /// <summary>[Command] Press on a right-edge control output socket starts a control cable.</summary>
    private void OnControlOutputDotPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        if (Node is not { } node || Canvas is not { } canvas)
            return;
        if (sender is not Border socket || socket.Tag is not ControlPortPin pin)
            return;

        canvas.BeginControlCable(node, pin.PortId, pin.Kind);
        e.Pointer.Capture(null);
        e.Handled = true;
    }
}
