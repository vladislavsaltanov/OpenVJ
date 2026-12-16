using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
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
    private const double CableDropMenuThresholdPx = 8.0;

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
    private Grid? _quickSearchOverlay;
    private Border? _quickSearchCard;
    private TextBox? _quickSearchBox;
    private ListBox? _quickSearchList;
    private TextBlock? _quickSearchEmpty;
    private readonly NodeQuickSearchViewModel _quickSearch = new();
    private NodeCanvasViewModel? _attachedModel;
    private MenuFlyout? _controlTargetPickerFlyout;
    private DispatcherTimer? _edgePanTimer;
    private IPointer? _panPointer;
    private MouseButton _panButton;
    private Point _panLastScreen;
    private Point _panStartScreen;
    private Point _lastPointerScreen;
    private bool _hasPointerScreen;
    private bool _panning;
    private bool _panMoved;

    public NodeCanvas()
    {
        InitializeComponent();
        WireQuickSearch();
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => TryFitInitialViewport();
        DetachedFromVisualTree += (_, _) =>
        {
            StopEdgePanTimer();
            CancelPan();
            CloseQuickSearch();
            DetachModel();
        };
    }

    private void WireQuickSearch()
    {
        _quickSearchOverlay = this.FindControl<Grid>("QuickSearchOverlay");
        _quickSearchCard = this.FindControl<Border>("QuickSearchCard");
        _quickSearchBox = this.FindControl<TextBox>("QuickSearchBox");
        _quickSearchList = this.FindControl<ListBox>("QuickSearchList");
        _quickSearchEmpty = this.FindControl<TextBlock>("QuickSearchEmpty");

        if (_quickSearchList is not null)
            _quickSearchList.ItemsSource = _quickSearch.Results;
        if (_quickSearchBox is not null)
            _quickSearchBox.TextChanged += (_, _) =>
            {
                _quickSearch.Query = _quickSearchBox.Text ?? string.Empty;
                SyncQuickSearchSelection();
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
            _lastPointerScreen = screen;
            _hasPointerScreen = true;
            (double x, double y) = model.ScreenToScene(screen.X, screen.Y);
            if (model.HitTestEdge(x, y, Math.Max(8.0, 10.0 / model.Zoom)) is { } edge)
            {
                model.DisconnectEdge(edge);
                e.Handled = true;
                return;
            }

            OpenAddNodeMenu(Viewport, x, y, showAtPointer: true, screenHint: screen);
            e.Handled = true;
            return;
        }

        if (props.IsLeftButtonPressed && e.ClickCount == 2 && CardOf(e.Source) is null && !IsHudButton(e.Source)
            && Model is { } dblModel)
        {
            Point screen = e.GetPosition(Viewport);
            (double x, double y) = dblModel.ScreenToScene(screen.X, screen.Y);
            if (dblModel.HitTestEdge(x, y, Math.Max(8.0, 10.0 / dblModel.Zoom)) is { } hitEdge)
            {
                dblModel.InsertRerouteOnEdge(hitEdge, x, y);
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
        _lastPointerScreen = screen;
        _hasPointerScreen = true;
        (double x, double y) = model.ScreenToScene(screen.X, screen.Y);
        if (_quickSearch.IsOpen)
            return;

        if (model.PendingEdge is not null)
        {
            if (!e.GetCurrentPoint(Viewport).Properties.IsLeftButtonPressed)
            {
                model.CancelCable();
                StopEdgePanTimer();
                return;
            }

            model.DragCable(x, y, CardOf(e.Source)?.DataContext as NodeViewModel, NodeCard.ControlInputPinOf(e.Source));
            EnsureEdgePanTimer();
            return;
        }

        if (!model.IsDraggingNode)
            StopEdgePanTimer();

        if (model.IsPaletteDragOver)
            return; // the palette preview owns HoveredEdge until the drop: the pointer hover must not fight it.

        if (CardOf(e.Source) is null)
            model.UpdateHoverEdge(x, y, Math.Max(8.0, 10.0 / model.Zoom));
        else if (model.HoveredEdge is not null)
            model.UpdateHoverEdge(double.NaN, double.NaN);
    }

    /// <summary>[Command] Finishes pan (selecting clicked edge or clearing selection) or completes a cable drag.</summary>
    private void OnViewportReleased(object? sender, PointerReleasedEventArgs e)
    {
        StopEdgePanTimer();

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
        Point releaseScreen = e.GetPosition(Viewport);
        (double rx, double ry) = model.ScreenToScene(releaseScreen.X, releaseScreen.Y);

        if (model.PendingEdge.IsControl)
        {
            ControlPortPin? explicitControlPin = NodeCard.ControlInputPinOf(e.Source);
            if (explicitControlPin is null)
            {
                NodeViewModel? snapped = model.FindNearestControlDropTarget(
                    rx, ry, model.PendingEdge.SignalKind, model.PendingEdge.FromId, out ControlPortPin? snappedPin);
                if (snapped is not null && (consumer is null || ReferenceEquals(consumer, snapped)))
                {
                    consumer = snapped;
                    explicitControlPin = snappedPin;
                }
            }

            if (consumer is null)
            {
                if (IsRealCableDrag(model, model.PendingEdge, releaseScreen))
                {
                    PortKind signalKind = model.PendingEdge.SignalKind;
                    model.DragCable(rx, ry, null, null);
                    OpenQuickSearch(rx, ry, releaseScreen, signalKind);
                    e.Handled = true;
                    return;
                }

                model.CancelCable();
                return;
            }

            if (!model.TryCompleteControlCable(consumer, explicitControlPin,
                    out EdgeViewModel? pending, out IReadOnlyList<ControlTargetCandidate> candidates)
                && pending is not null && candidates.Count > 0)
            {
                OpenControlTargetPicker(model, pending, consumer, card ?? (Avalonia.Controls.Control)Viewport, candidates);
            }
            return;
        }

        int explicitPort = NodeCard.InputPortOf(e.Source) ?? -1;
        if (consumer is null)
        {
            consumer = model.FindNearestVideoDropTarget(rx, ry, model.PendingEdge.FromId, out int snappedPort);
            if (consumer is not null && explicitPort < 0)
                explicitPort = snappedPort;
        }

        if (consumer is null)
        {
            if (IsRealCableDrag(model, model.PendingEdge, releaseScreen))
            {
                model.DragCable(rx, ry, null, null);
                OpenQuickSearch(rx, ry, releaseScreen, PortKind.Video);
                e.Handled = true;
                return;
            }

            model.CancelCable();
            return;
        }

        int port = explicitPort >= 0 ? explicitPort : model.NextFreePort(consumer);
        if (port < 0)
        {
            model.CancelCable();
            return;
        }

        model.CompleteCable(consumer, port);
    }

    private static bool IsRealCableDrag(NodeCanvasViewModel model, EdgeViewModel pending, Point releaseScreen)
    {
        double startScreenX = (pending.X1 * model.Zoom) + model.PanX;
        double startScreenY = (pending.Y1 * model.Zoom) + model.PanY;
        double dx = releaseScreen.X - startScreenX;
        double dy = releaseScreen.Y - startScreenY;
        return (dx * dx) + (dy * dy) >= CableDropMenuThresholdPx * CableDropMenuThresholdPx;
    }

    private void OpenControlTargetPicker(
        NodeCanvasViewModel model,
        EdgeViewModel pending,
        NodeViewModel target,
        Avalonia.Controls.Control anchor,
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

        _controlTargetPickerFlyout = flyout;
        // Guarantee no preview wire remains stuck if the user dismisses the flyout via Esc or outside click.
        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(_controlTargetPickerFlyout, flyout))
                _controlTargetPickerFlyout = null;
            model.CancelCable();
        };
        flyout.ShowAt(anchor, showAtPointer: true);
    }

    /// <summary>[Command] Cancels any in-flight canvas interaction (quick search, target picker, or dragged cable).</summary>
    public bool CancelActiveInteraction()
    {
        if (_quickSearch.IsOpen)
        {
            CloseQuickSearch();
            return true;
        }

        if (_controlTargetPickerFlyout is { IsOpen: true } flyout)
        {
            flyout.Hide();
            Model?.CancelCable();
            return true;
        }

        if (Model?.PendingEdge is not null)
        {
            StopEdgePanTimer();
            Model.CancelCable();
            return true;
        }

        return false;
    }

    /// <summary>[Command] Card drag moved: remember its screen pointer so edge panning can keep panning while stationary.</summary>
    internal void TrackCardDragPointer(PointerEventArgs e)
    {
        _lastPointerScreen = e.GetPosition(Viewport);
        _hasPointerScreen = true;
        EnsureEdgePanTimer();
    }

    private void EnsureEdgePanTimer()
    {
        if (_edgePanTimer is not null)
            return;

        _edgePanTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _edgePanTimer.Tick += OnEdgePanTick;
        _edgePanTimer.Start();
    }

    private void StopEdgePanTimer()
    {
        if (_edgePanTimer is null)
            return;

        _edgePanTimer.Stop();
        _edgePanTimer.Tick -= OnEdgePanTick;
        _edgePanTimer = null;
    }

    private void OnEdgePanTick(object? sender, EventArgs e)
    {
        NodeCanvasViewModel? model = Model;
        if (model is null || !_hasPointerScreen || (model.PendingEdge is null && !model.IsDraggingNode))
        {
            StopEdgePanTimer();
            return;
        }

        double width = Viewport.Bounds.Width;
        double height = Viewport.Bounds.Height;
        if (width <= 1d || height <= 1d)
            return;

        Point pointer = _lastPointerScreen;
        if (model.PendingEdge is not null)
        {
            model.PanCableAtEdge(pointer.X, pointer.Y, width, height);
            return;
        }

        if (model.IsDraggingNode)
            model.PanNodeAtEdge(pointer.X, pointer.Y, width, height);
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
        {
            model.SelectEdge(edge);
            if (edge.IsControl)
                model.OpenControlEdgeParams(edge);
            else
                model.CloseParams();
        }
        else
        {
            model.Select(null);
        }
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

        Point screen = new(Viewport.Bounds.Width * 0.5, Viewport.Bounds.Height * 0.35);
        (double cx, double cy) = model.ScreenToScene(screen.X, screen.Y);
        OpenAddNodeMenu(anchor, cx, cy, showAtPointer: false, screenHint: screen);
    }

    private void OnQuickSearchClicked(object? sender, RoutedEventArgs e)
    {
        if (Model is not { } model)
            return;

        Point screen = new(Math.Max(12, Viewport.Bounds.Width * 0.5 - 150), 40);
        (double cx, double cy) = model.ScreenToScene(Viewport.Bounds.Width * 0.5, Viewport.Bounds.Height * 0.35);
        OpenQuickSearch(cx, cy, screen);
    }

    private void OpenAddNodeMenu(
        Avalonia.Controls.Control target,
        double sceneX,
        double sceneY,
        bool showAtPointer,
        Point? screenHint = null)
    {
        if (Model is not { } model)
            return;

        IReadOnlyList<NodePaletteEntry> entries = NodeQuickSearchViewModel.BuildEntries(model.Catalog);

        MenuItem quickSearchItem = new() { Header = "Быстрый поиск... (Tab)" };
        quickSearchItem.Click += (_, _) => OpenQuickSearch(sceneX, sceneY, screenHint);

        MenuItem mediaMenu = new() { Header = "Медиа" };
        MenuItem generatorsMenu = new() { Header = "Генераторы" };
        MenuItem effectsMenu = new() { Header = "Эффекты" };
        MenuItem compositeMenu = new() { Header = "Композитинг и выход" };
        MenuItem signalsMenu = new() { Header = "Сигналы" };

        Dictionary<EffectCategory, MenuItem> effectCategories = new();
        MenuItem signalSourcesMenu = new() { Header = "Источники" };
        MenuItem signalProcessorsMenu = new() { Header = "Обработка" };
        MenuItem signalMathMenu = new() { Header = "Математика" };
        List<NodePaletteEntry> legacyMath = new();

        for (int i = 0; i < entries.Count; i++)
        {
            NodePaletteEntry entry = entries[i];
            switch (entry.Kind)
            {
                case NodePaletteKind.Source:
                case NodePaletteKind.PickVideo:
                    mediaMenu.Items.Add(MakeEntryItem(entry, sceneX, sceneY));
                    break;

                case NodePaletteKind.Merge:
                case NodePaletteKind.Output:
                case NodePaletteKind.Reroute:
                    compositeMenu.Items.Add(MakeEntryItem(entry, sceneX, sceneY));
                    break;

                case NodePaletteKind.Effect when entry.EffectCategory is { } category:
                    // Promote generators alongside Media sources at top level so Solid Color/Image/Video Loop are easy to find.
                    if (category == EffectCategory.Generator)
                    {
                        generatorsMenu.Items.Add(MakeEntryItem(entry, sceneX, sceneY));
                        break;
                    }

                    if (!effectCategories.TryGetValue(category, out MenuItem? catMenu))
                    {
                        catMenu = new MenuItem { Header = NodeQuickSearchViewModel.CategoryLabel(category) };
                        effectCategories[category] = catMenu;
                        effectsMenu.Items.Add(catMenu);
                    }
                    catMenu.Items.Add(MakeEntryItem(entry, sceneX, sceneY));
                    break;

                case NodePaletteKind.Control:
                    switch (entry.ControlGroup)
                    {
                        case ControlMenuGroup.Featured:
                            signalsMenu.Items.Add(MakeEntryItem(entry, sceneX, sceneY));
                            break;
                        case ControlMenuGroup.Sources:
                            signalSourcesMenu.Items.Add(MakeEntryItem(entry, sceneX, sceneY));
                            break;
                        case ControlMenuGroup.Processors:
                            signalProcessorsMenu.Items.Add(MakeEntryItem(entry, sceneX, sceneY));
                            break;
                        case ControlMenuGroup.Math:
                            signalMathMenu.Items.Add(MakeEntryItem(entry, sceneX, sceneY));
                            break;
                        case ControlMenuGroup.MathLegacy:
                            legacyMath.Add(entry);
                            break;
                    }
                    break;
            }
        }

        if (legacyMath.Count > 0)
        {
            signalMathMenu.Items.Add(new Separator());
            for (int i = 0; i < legacyMath.Count; i++)
                signalMathMenu.Items.Add(MakeEntryItem(legacyMath[i], sceneX, sceneY));
        }

        if (signalsMenu.Items.Count > 0)
            signalsMenu.Items.Add(new Separator());
        signalsMenu.Items.Add(signalSourcesMenu);
        signalsMenu.Items.Add(signalProcessorsMenu);
        signalsMenu.Items.Add(signalMathMenu);

        MenuFlyout flyout = new()
        {
            Items =
            {
                quickSearchItem,
                new Separator(),
                mediaMenu,
                generatorsMenu,
                effectsMenu,
                compositeMenu,
                signalsMenu,
            },
        };

        flyout.ShowAt(target, showAtPointer);
    }

    private MenuItem MakeEntryItem(NodePaletteEntry entry, double sceneX, double sceneY)
    {
        MenuItem item = new() { Header = entry.Title };
        item.Click += (_, _) => ExecutePaletteEntry(entry, sceneX, sceneY);
        return item;
    }

    private void OpenQuickSearch(double sceneX, double sceneY, Point? screenHint, PortKind? filterInputKind = null)
    {
        if (Model is not { } model || _quickSearchOverlay is null || _quickSearchCard is null || _quickSearchBox is null)
            return;

        if (filterInputKind is null && model.PendingEdge is not null)
            model.CancelCable();

        _quickSearch.Open(model.Catalog, sceneX, sceneY, filterInputKind);
        _quickSearchBox.PlaceholderText = _quickSearch.SearchPlaceholder;

        double maxX = Math.Max(8, Viewport.Bounds.Width - 312);
        double maxY = Math.Max(8, Viewport.Bounds.Height - 324);
        Point pos = screenHint ?? new Point(Viewport.Bounds.Width * 0.5 - 150, Viewport.Bounds.Height * 0.25);
        double x = Math.Clamp(pos.X, 8, maxX);
        double y = Math.Clamp(pos.Y, 8, maxY);
        _quickSearchCard.Margin = new Thickness(x, y, 0, 0);

        _quickSearchBox.Text = string.Empty;
        _quickSearchOverlay.IsVisible = true;
        SyncQuickSearchSelection();

        Avalonia.Threading.Dispatcher.UIThread.Post(
            () => _quickSearchBox.Focus(),
            Avalonia.Threading.DispatcherPriority.Input);
    }

    private void CloseQuickSearch(bool cancelPendingCable = true)
    {
        _quickSearch.Close();
        if (_quickSearchOverlay is not null)
            _quickSearchOverlay.IsVisible = false;
        if (cancelPendingCable)
            Model?.CancelCable();
        Viewport.Focus();
    }

    private void SyncQuickSearchSelection()
    {
        if (_quickSearchList is not null)
        {
            _quickSearchList.SelectedIndex = _quickSearch.SelectedIndex;
            if (_quickSearch.SelectedEntry is { } selected)
                _quickSearchList.ScrollIntoView(selected);
        }

        if (_quickSearchEmpty is not null)
            _quickSearchEmpty.IsVisible = _quickSearch.IsEmpty;
    }

    private void CommitQuickSearchSelection()
    {
        if (_quickSearch.SelectedEntry is not { } entry)
            return;

        double x = _quickSearch.TargetSceneX;
        double y = _quickSearch.TargetSceneY;
        bool forCableDrop = _quickSearch.FilterInputKind is not null;
        CloseQuickSearch(cancelPendingCable: !forCableDrop);

        if (forCableDrop)
            ExecuteCableDropEntry(entry, x, y);
        else
            ExecutePaletteEntry(entry, x, y);
    }

    private void ExecuteCableDropEntry(NodePaletteEntry entry, double sceneX, double sceneY)
    {
        if (Model is not { } model)
            return;

        if (!model.TryCreateAndConnectFromPendingCable(
                entry, sceneX, sceneY,
                out NodeViewModel? createdNode,
                out EdgeViewModel? pending,
                out IReadOnlyList<ControlTargetCandidate> candidates)
            && createdNode is not null
            && pending is not null
            && candidates.Count > 0)
        {
            OpenControlTargetPicker(model, pending, createdNode, Viewport, candidates);
        }
    }

    private async void ExecutePaletteEntry(NodePaletteEntry entry, double sceneX, double sceneY)
    {
        if (Model is not { } model)
            return;

        switch (entry.Kind)
        {
            case NodePaletteKind.Source:
                model.AddSourceNode(entry.Id, sceneX, sceneY);
                break;

            case NodePaletteKind.PickVideo:
                if (model.PickVideoSourceRequested is null)
                    return;
                string? sourceId = await model.PickVideoSourceRequested().ConfigureAwait(true);
                if (!string.IsNullOrEmpty(sourceId))
                    model.AddSourceNode(sourceId, sceneX, sceneY);
                break;

            case NodePaletteKind.Merge:
                model.AddMergeNode(sceneX, sceneY);
                break;

            case NodePaletteKind.Output:
                model.AddOutputNode(sceneX, sceneY);
                break;

            case NodePaletteKind.Reroute:
                model.AddRerouteNode(sceneX, sceneY);
                break;

            case NodePaletteKind.Control:
                model.AddControlNode(entry.Id, sceneX, sceneY);
                break;

            case NodePaletteKind.Effect:
                if (model.EffectById(entry.Id) is { } effect)
                    model.DropPaletteEffect(effect, sceneX, sceneY, overCard: true);
                break;
        }
    }

    private void OnQuickSearchBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        CloseQuickSearch();
        e.Handled = true;
    }

    private void OnQuickSearchCardPressed(object? sender, PointerPressedEventArgs e)
        => e.Handled = true;

    private void OnQuickSearchKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
                _quickSearch.MoveSelection(1);
                SyncQuickSearchSelection();
                e.Handled = true;
                break;

            case Key.Up:
                _quickSearch.MoveSelection(-1);
                SyncQuickSearchSelection();
                e.Handled = true;
                break;

            case Key.Enter:
                CommitQuickSearchSelection();
                e.Handled = true;
                break;

            case Key.Escape:
                CloseQuickSearch();
                e.Handled = true;
                break;
        }
    }

    private void OnQuickSearchListReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left)
            return;

        Visual? visual = e.Source as Visual;
        while (visual is not null && !ReferenceEquals(visual, _quickSearchList))
        {
            if (visual is ListBoxItem item && item.DataContext is NodePaletteEntry entry)
            {
                _quickSearch.SelectedIndex = _quickSearch.Results.IndexOf(entry);
                CommitQuickSearchSelection();
                e.Handled = true;
                return;
            }
            visual = visual.GetVisualParent();
        }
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

    /// <summary>[Command] Tab opens quick search; H frames all nodes; Delete cuts selected card; Escape cancels cable or selection.</summary>
    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (Model is not { } model)
            return;

        if (_quickSearch.IsOpen)
        {
            if (e.Key == Key.Escape)
            {
                CloseQuickSearch();
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.Tab)
        {
            Point screen = _hasPointerScreen
                ? _lastPointerScreen
                : new Point(Viewport.Bounds.Width * 0.5, Viewport.Bounds.Height * 0.35);
            (double sx, double sy) = model.ScreenToScene(screen.X, screen.Y);
            OpenQuickSearch(sx, sy, screen);
            e.Handled = true;
            return;
        }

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
        string? effectId = e.DataTransfer.TryGetText();
        bool isPalette = effectId is { Length: > 0 };
        e.DragEffects = isPalette ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;

        if (!isPalette || Model is not { } model)
            return;

        if (model.EffectById(effectId!) is null)
        {
            model.EndPaletteDrag();
            return;
        }

        Point screen = e.GetPosition(Viewport);
        _lastPointerScreen = screen;
        _hasPointerScreen = true;
        (double x, double y) = model.ScreenToScene(screen.X, screen.Y);
        model.UpdatePaletteDrag(x, y, CardOf(e.Source) is not null);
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
            model.EndPaletteDrag();
            return;
        }

        IEffect? effect = model.EffectById(effectId);
        if (effect is null)
        {
            model.EndPaletteDrag();
            return;
        }

        Point screen = e.GetPosition(Viewport);
        _lastPointerScreen = screen;
        _hasPointerScreen = true;
        (double x, double y) = model.ScreenToScene(screen.X, screen.Y);
        model.DropPaletteEffect(effect, x, y, CardOf(e.Source) is not null);
        model.EndPaletteDrag();
        e.Handled = true;
    }

    /// <summary>[Command] Palette drag left the canvas (or was Esc-cancelled): clear the cable preview.</summary>
    private void OnDragLeave(object? sender, DragEventArgs e)
        => Model?.EndPaletteDrag();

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
