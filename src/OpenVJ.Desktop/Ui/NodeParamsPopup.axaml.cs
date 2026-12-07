using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace OpenVJ.Desktop.Ui;

/// <summary>Parameter popover view: declared param rows plus the dynamic step-stack picker for <c>ctrl.combine</c>.</summary>
public sealed partial class NodeParamsPopup : UserControl
{
    private bool _pointerGestureActive;
    private IPointer? _gesturePointer;

    public NodeParamsPopup()
    {
        InitializeComponent();
        AddHandler(PointerPressedEvent, OnChildPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnChildPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        PointerCaptureLost += OnPopupCaptureLost;
        DetachedFromVisualTree += (_, _) => CancelPointerGesture();
    }

    private void OnChildPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_pointerGestureActive || DataContext is not NodeParamsViewModel vm)
            return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        if (!IsContinuousControl(e.Source))
            return;

        _pointerGestureActive = true;
        _gesturePointer = e.Pointer;
        vm.BeginGesture("Редактирование параметра");
    }

    private void OnChildPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_pointerGestureActive || e.InitialPressMouseButton != MouseButton.Left)
            return;
        if (_gesturePointer is not null && !ReferenceEquals(e.Pointer, _gesturePointer))
            return;

        _pointerGestureActive = false;
        _gesturePointer = null;
        (DataContext as NodeParamsViewModel)?.CommitGesture("Редактирование параметра");
    }

    private void OnPopupCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_pointerGestureActive)
        {
            _pointerGestureActive = false;
            _gesturePointer = null;
            (DataContext as NodeParamsViewModel)?.CommitGesture("Редактирование параметра");
        }
    }

    private void CancelPointerGesture()
    {
        if (!_pointerGestureActive)
            return;

        _pointerGestureActive = false;
        _gesturePointer = null;
        (DataContext as NodeParamsViewModel)?.CancelGesture();
    }

    private static bool IsContinuousControl(object? source)
    {
        Visual? visual = source as Visual;
        while (visual is not null)
        {
            if (visual is TextBox or Button)
                return false;
            if (visual is ParamSlider or Slider or ColorPickerControl or GradientEditorControl)
                return true;
            if (visual is NodeParamsPopup)
                return false;
            visual = visual.GetVisualParent();
        }

        return false;
    }

    private void OnAddCombineStepClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button anchor || DataContext is not NodeParamsViewModel { CombineRack: { } rack })
            return;

        MenuFlyout flyout = new();
        for (int i = 0; i < rack.StepOptions.Count; i++)
        {
            CombineStepOption option = rack.StepOptions[i];
            MenuItem item = new() { Header = option.Title };
            item.Click += (_, _) => rack.AddStep(option.Op);
            flyout.Items.Add(item);
        }

        flyout.ShowAt(anchor, showAtPointer: false);
    }
}
