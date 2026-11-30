using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Interactive TouchDesigner-style node canvas (spec §11.2): cursor-centered wheel zoom, middle-click or
/// empty-canvas panning, cable wiring, hotkey framing (H), and palette drag-drop.
/// </summary>
public sealed partial class NodeCanvas : UserControl
{
    private const double PanThresholdPx = 3.0;

    // Must match DropEffectOnEdge's SnapDistance (NodeCanvasViewModel.cs:1351): the preview highlights
    // exactly the cable the drop would splice.
    private const double PaletteSnap = 18d;

    /// <summary>Data payload of a palette drag: the effect id travels as text so no type is shared across controls.</summary>
    public const string EffectDragFormat = "openvj.effect-id";

    private Panel Viewport => _viewport ??= this.FindControl<Panel>("ViewportPanel")
        ?? throw new InvalidOperationException("The canvas XAML lost its ViewportPanel.");

    private Grid SurfaceGrid => _surface ??= this.FindControl<Grid>("Surface")
        ?? throw new InvalidOperationException("The canvas XAML lost its Surface grid.");

    /// <summary>Transformed scene grid used by child cards to measure zoom/pan-invariant scene coordinates.</summary>
    internal Grid SurfaceElement => SurfaceGrid;

    /// <summary>[Query] Converts pointer event coordinates via static Viewport bounds to exact scene space.</summary>
    internal Point ScenePositionOf(PointerEventArgs e)
    {
        Point screen = e.GetPosition(Viewport);
        if (Model is not { } model)
            return screen;

        (double x, double y) = model.ScreenToScene(screen.X, screen.Y);
        return new Point(x, y);
    }

    private Panel? _viewport;
    private Grid? _surface;
    private NodeCanvasViewModel? _attachedModel;
    private IPointer? _panPointer;
    private MouseButton _panButton;
    private Point _panLastScreen;
    private Point _panStartScreen;
    private bool _panning;
    private bool _panMoved;
    private bool _paletteDragOver;

    public NodeCanvas()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => TryFitInitialViewport();
        DetachedFromVisualTree += (_, _) =>
        {
            CancelPan();
            DetachModel();
        };
    }

    private NodeCanvasViewModel? Model => DataContext as NodeCanvasViewModel;

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        DetachModel();
        if (Model is not { } model)
            return;

        _attachedModel = model;
        model.ViewFitRequested += OnViewFitRequested;
        TryFitInitialViewport();
    }

    private void TryFitInitialViewport()
    {
        if (Model is { Nodes.Count: > 0 } model && !model.HasCustomViewport
            && Viewport.Bounds.Width > 10 && Viewport.Bounds.Height > 10)
        {
            model.FitToView(Viewport.Bounds.Width, Viewport.Bounds.Height);
        }
    }

    private void DetachModel()
    {
        if (_attachedModel is null)
            return;

        _attachedModel.ViewFitRequested -= OnViewFitRequested;
        _attachedModel = null;
    }

    private void OnViewFitRequested()
    {
        if (Model is not { } model)
            return;
        if (Viewport.Bounds.Width > 10 && Viewport.Bounds.Height > 10)
        {
            model.FitToView(Viewport.Bounds.Width, Viewport.Bounds.Height);
            return;
        }

        // Initial Load often runs before the first measure pass; re-try once Loaded layout settles.
        Avalonia.Threading.Dispatcher.UIThread.Post(
            TryFitInitialViewport,
            Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void OnViewportSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (Model is not { Nodes.Count: > 0 } model || model.HasCustomViewport)
            return;
        if (e.NewSize.Width <= 10 || e.NewSize.Height <= 10)
            return;

        model.FitToView(e.NewSize.Width, e.NewSize.Height);
    }

    /// <summary>[Command] Mouse wheel zooms smoothly around the cursor position.</summary>
    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        NodeCanvasViewModel? model = Model;
        if (model is null || Math.Abs(e.Delta.Y) < double.Epsilon)
            return;

        Point pivot = e.GetPosition(Viewport);
        double factor = e.Delta.Y > 0 ? 1.12 : 1.0 / 1.12;
        model.ZoomAt(model.Zoom * factor, pivot.X, pivot.Y);
        e.Handled = true;
    }

    /// <summary>[Command] Middle mouse or empty LMB pans; right-click cuts a cable or opens Add Node menu.</summary>
    private void OnViewportPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled)
            return;

        Viewport.Focus();
        PointerPointProperties props = e.GetCurrentPoint(Viewport).Properties;
        if (props.IsRightButtonPressed && CardOf(e.Source) is null && !IsHudButton(e.Source) && Model is { } model)
        {
            Point screen = e.GetPosition(Viewport);
            (double x, double y) = model.ScreenToScene(screen.X, screen.Y);
            if (model.HitTestEdge(x, y, Math.Max(8.0, 10.0 / model.Zoom)) is { } edge)
            {
                if (edge.IsControl)
                    OpenControlEdgeContextMenu(model, edge);
                else
                    model.DisconnectEdge(edge);
                e.Handled = true;
                return;
            }

            OpenAddNodeMenu(Viewport, x, y, showAtPointer: true);
            e.Handled = true;
            return;
        }

        if (props.IsLeftButtonPressed && e.ClickCount == 2 && CardOf(e.Source) is null && !IsHudButton(e.Source)
            && Model is { } dblModel)
        {
            Point screen = e.GetPosition(Viewport);
            (double x, double y) = dblModel.ScreenToScene(screen.X, screen.Y);
            if (dblModel.HitTestEdge(x, y, Math.Max(8.0, 10.0 / dblModel.Zoom)) is { IsControl: true } controlEdge)
            {
                dblModel.OpenControlEdgeParams(controlEdge);
                e.Handled = true;
                return;
            }
        }

        bool middle = props.IsMiddleButtonPressed;
        bool leftOnBackground = props.IsLeftButtonPressed && CardOf(e.Source) is null && !IsHudButton(e.Source);
        if (!middle && !leftOnBackground)
            return;

        _panning = true;
        _panMoved = false;
        _panPointer = e.Pointer;
        _panButton = middle ? MouseButton.Middle : MouseButton.Left;
        _panStartScreen = e.GetPosition(Viewport);
        _panLastScreen = _panStartScreen;
        e.Pointer.Capture(Viewport);
        e.Handled = true;
    }

    /// <summary>[Command] Advances viewport pan, cable head drag, or cable hover highlight.</summary>
    private void OnViewportMoved(object? sender, PointerEventArgs e)
    {
        NodeCanvasViewModel? model = Model;
        if (model is null)
            return;

        if (_panning && ReferenceEquals(e.Pointer, _panPointer))
        {
            PointerPointProperties props = e.GetCurrentPoint(Viewport).Properties;
            bool stillHeld = _panButton == MouseButton.Middle ? props.IsMiddleButtonPressed : props.IsLeftButtonPressed;
            if (!stillHeld)
            {
                EndPan(selectBackground: false, default);
                return;
            }

            Point current = e.GetPosition(Viewport);
            if (!_panMoved)
            {
                double sx = current.X - _panStartScreen.X;
                double sy = current.Y - _panStartScreen.Y;
                if ((sx * sx) + (sy * sy) >= PanThresholdPx * PanThresholdPx)
                    _panMoved = true;
            }

            model.PanBy(current.X - _panLastScreen.X, current.Y - _panLastScreen.Y);
            _panLastScreen = current;
            e.Handled = true;
            return;
        }

        Point screen = e.GetPosition(Viewport);
        (double x, double y) = model.ScreenToScene(screen.X, screen.Y);
        if (model.PendingEdge is not null)
        {
            if (!e.GetCurrentPoint(Viewport).Properties.IsLeftButtonPressed)
            {
                model.CancelCable();
                return;
            }

            model.DragCable(x, y, CardOf(e.Source)?.DataContext as NodeViewModel, NodeCard.ControlInputPinOf(e.Source));
            return;
        }

        if (_paletteDragOver)
            return; // the palette preview at 18 px owns HoveredEdge until the drop: the 10 px hover must not fight it.

        if (CardOf(e.Source) is null)
            model.UpdateHoverEdge(x, y, Math.Max(8.0, 10.0 / model.Zoom));
        else if (model.HoveredEdge is not null)
            model.UpdateHoverEdge(double.NaN, double.NaN);
    }

    /// <summary>[Command] Finishes pan (selecting clicked edge or clearing selection) or completes a cable drag.</summary>
    private void OnViewportReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_panning && ReferenceEquals(e.Pointer, _panPointer))
        {
            bool selectBackground = !_panMoved && e.InitialPressMouseButton == MouseButton.Left;
            EndPan(selectBackground, e.GetPosition(Viewport));
            e.Handled = true;
            return;
        }

        NodeCanvasViewModel? model = Model;
        if (model?.PendingEdge is null)
            return;

        NodeCard? card = CardOf(e.Source);
        NodeViewModel? consumer = card?.DataContext as NodeViewModel;
        if (model.PendingEdge.IsControl)
        {
            if (consumer is null)
            {
                model.CancelCable();
                return;
            }

            ControlPortPin? explicitControlPin = NodeCard.ControlInputPinOf(e.Source);
            if (!model.TryCompleteControlCable(consumer, explicitControlPin,
                    out EdgeViewModel? pending, out IReadOnlyList<ControlTargetCandidate> candidates)
                && pending is not null && candidates.Count > 0 && card is not null)
            {
                OpenControlTargetPicker(model, pending, consumer, card, candidates);
            }
            return;
        }

        int explicitPort = NodeCard.InputPortOf(e.Source) ?? -1;
        int port = consumer is null
            ? -1
            : (explicitPort >= 0 ? explicitPort : model.NextFreePort(consumer));
        if (consumer is null || port < 0)
        {
            model.CancelCable();
            return;
        }

        model.CompleteCable(consumer, port);
    }

    private static void OpenControlTargetPicker(
        NodeCanvasViewModel model,
        EdgeViewModel pending,
        NodeViewModel target,
        NodeCard anchor,
        IReadOnlyList<ControlTargetCandidate> candidates)
    {
        MenuFlyout flyout = new();
        for (int i = 0; i < candidates.Count; i++)
        {
            ControlTargetCandidate choice = candidates[i];
            MenuItem item = new() { Header = choice.Label };
            item.Click += (_, _) => model.CompleteControlCableToTarget(pending, target, choice);
            flyout.Items.Add(item);
        }

        flyout.ShowAt(anchor, showAtPointer: true);
    }

    private void OpenControlEdgeContextMenu(NodeCanvasViewModel model, EdgeViewModel edge)
    {
        MenuItem edit = new() { Header = "Параметры связи..." };
        edit.Click += (_, _) => model.OpenControlEdgeParams(edge);

        MenuItem delete = new() { Header = "Удалить связь (Del)" };
        delete.Click += (_, _) => model.DisconnectEdge(edge);

        MenuFlyout flyout = new() { Items = { edit, delete } };
        flyout.ShowAt(Viewport, showAtPointer: true);
    }

    private void OnViewportCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_panning)
            CancelPan();
    }

    private void EndPan(bool selectBackground, Point releaseScreen)
    {
        CancelPan();
        if (!selectBackground || Model is not { } model)
            return;

        (double x, double y) = model.ScreenToScene(releaseScreen.X, releaseScreen.Y);
        if (model.HitTestEdge(x, y, Math.Max(8.0, 10.0 / model.Zoom)) is { } edge)
            model.SelectEdge(edge);
        else
            model.Select(null);
    }

    private void CancelPan()
    {
        IPointer? pointer = _panPointer;
        _panning = false;
        _panMoved = false;
        _panPointer = null;
        if (pointer is not null && ReferenceEquals(pointer.Captured, Viewport))
            pointer.Capture(null);
    }

    private void OnAddNodeClicked(object? sender, RoutedEventArgs e)
    {
        if (Model is not { } model || sender is not Avalonia.Controls.Control anchor)
            return;

        (double cx, double cy) = model.ScreenToScene(Viewport.Bounds.Width * 0.5, Viewport.Bounds.Height * 0.35);
        OpenAddNodeMenu(anchor, cx, cy, showAtPointer: false);
    }

    private void OpenAddNodeMenu(Avalonia.Controls.Control target, double sceneX, double sceneY, bool showAtPointer)
    {
        if (Model is not { } model)
            return;

        MenuItem cam1 = new() { Header = "Медиа: Камера 1" };
        cam1.Click += (_, _) => model.AddSourceNode("src.camera.1", sceneX, sceneY);

        MenuItem cam2 = new() { Header = "Медиа: Камера 2 (фон)" };
        cam2.Click += (_, _) => model.AddSourceNode("src.camera.bg", sceneX, sceneY);

        MenuItem video = new() { Header = "Медиа: Видеофайл..." };
        video.Click += async (_, _) =>
        {
            if (model.PickVideoSourceRequested is null)
                return;
            string? sourceId = await model.PickVideoSourceRequested().ConfigureAwait(true);
            if (!string.IsNullOrEmpty(sourceId))
                model.AddSourceNode(sourceId, sceneX, sceneY);
        };

        MenuItem merge = new() { Header = "Композитинг: Объединение (Merge)" };
        merge.Click += (_, _) => model.AddMergeNode(sceneX, sceneY);

        MenuItem output = new() { Header = "Выход: Output" };
        output.Click += (_, _) => model.AddOutputNode(sceneX, sceneY);

        MenuFlyout flyout = new()
        {
            Items =
            {
                cam1,
                cam2,
                video,
                new Separator(),
                merge,
                output,
                new Separator(),
            },
        };

        for (int i = 0; i < ControlNodeCatalog.All.Count; i++)
        {
            ControlNodeDescriptor descriptor = ControlNodeCatalog.All[i];
            MenuItem ctrlItem = new() { Header = $"Сигнал: {descriptor.Title}" };
            ctrlItem.Click += (_, _) => model.AddControlNode(descriptor.Id, sceneX, sceneY);
            flyout.Items.Add(ctrlItem);
        }

        flyout.ShowAt(target, showAtPointer);
    }

    private void OnFitClicked(object? sender, RoutedEventArgs e)
        => Model?.FitToView(Viewport.Bounds.Width, Viewport.Bounds.Height);

    private void OnAutoLayoutClicked(object? sender, RoutedEventArgs e)
    {
        if (Model is not { } model)
            return;
        model.ResetLayout();
        model.FitToView(Viewport.Bounds.Width, Viewport.Bounds.Height);
    }

    private void OnResetZoomClicked(object? sender, RoutedEventArgs e)
        => Model?.ZoomAt(1.0, Viewport.Bounds.Width / 2.0, Viewport.Bounds.Height / 2.0);

    /// <summary>[Command] H frames all nodes; Delete cuts selected card; Escape cancels cable or selection.</summary>
    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (Model is not { } model)
            return;

        if (e.Key == Key.H)
        {
            model.FitToView(Viewport.Bounds.Width, Viewport.Bounds.Height);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            model.CancelCable();
            model.Select(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Delete && model.DeleteSelected())
            e.Handled = true;
    }

    /// <summary>[Command] Palette drag over the canvas: accept it, previewing the cable the drop would splice.</summary>
    private void OnDragOver(object? sender, DragEventArgs e)
    {
        _paletteDragOver = false;
        bool isPalette = e.DataTransfer.TryGetText() is { Length: > 0 };
        e.DragEffects = isPalette ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;

        if (!isPalette || Model is not { } model)
            return;

        Point screen = e.GetPosition(Viewport);
        (double x, double y) = model.ScreenToScene(screen.X, screen.Y);

        // Cards occlude cables: the drop over a card goes standalone, so no cable may promise a splice there.
        // The scene-position guard carries the decision (headlessly pinned); the visual-tree source is only
        // a second signal, since drag-event source semantics are not something a test can pin.
        if (CardOf(e.Source) is not null || model.NodeAt(x, y) is not null)
        {
            model.UpdateHoverEdge(double.NaN, double.NaN);
            return;
        }

        if (model.EffectById(e.DataTransfer.TryGetText()!) is null)
        {
            model.UpdateHoverEdge(double.NaN, double.NaN);
            return;
        }

        model.UpdateHoverEdge(x, y, PaletteSnap, videoOnly: true);
        _paletteDragOver = true;
    }

    /// <summary>
    /// [Command] Drop of a palette effect: on a cable it splits the cable, otherwise appends standalone.
    /// A drop over a card never splices — cards occlude cables — so it lands standalone at the drop point.
    /// </summary>
    private void OnDrop(object? sender, DragEventArgs e)
    {
        NodeCanvasViewModel? model = Model;
        if (model is null)
            return;

        if (e.DataTransfer.TryGetText() is not { Length: > 0 } effectId)
        {
            model.UpdateHoverEdge(double.NaN, double.NaN);
            return;
        }

        IEffect? effect = model.EffectById(effectId);
        if (effect is null)
        {
            model.UpdateHoverEdge(double.NaN, double.NaN);
            return;
        }

        Point screen = e.GetPosition(Viewport);
        (double x, double y) = model.ScreenToScene(screen.X, screen.Y);
        if (CardOf(e.Source) is not null || model.NodeAt(x, y) is not null || !model.DropEffectOnEdge(effect, x, y))
            model.AddEffectStandalone(effect, x, y);

        _paletteDragOver = false;
        model.UpdateHoverEdge(double.NaN, double.NaN);
        e.Handled = true;
    }

    /// <summary>[Command] Palette drag left the canvas (or was Esc-cancelled): clear the cable preview.</summary>
    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        _paletteDragOver = false;
        if (Model is { } model)
            model.UpdateHoverEdge(double.NaN, double.NaN);
    }

    private static bool IsHudButton(object? source)
    {
        Visual? visual = source as Visual;
        while (visual is not null)
        {
            if (visual is Button)
                return true;
            if (visual is Panel panel && panel.Name == "ViewportPanel")
                return false;
            visual = visual.GetVisualParent();
        }

        return false;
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
