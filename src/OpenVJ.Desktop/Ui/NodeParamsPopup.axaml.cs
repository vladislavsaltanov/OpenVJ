using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace OpenVJ.Desktop.Ui;

/// <summary>Parameter popover view: declared param rows plus the dynamic step-stack picker for <c>ctrl.combine</c>.</summary>
public sealed partial class NodeParamsPopup : UserControl
{
    private bool _pointerGestureActive;
    private IPointer? _gesturePointer;
    private TextBox? _activeValueEditor;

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
        if (_activeValueEditor is { IsVisible: true } active && !IsDescendantOf(e.Source as Visual, active))
            CommitValueEditor(active, commit: true);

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

    private void OnParamHeaderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount != 2 || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        if (sender is not Border { DataContext: ParamViewModel param })
            return;

        if (!_pointerGestureActive && DataContext is NodeParamsViewModel vm)
        {
            vm.BeginGesture($"Сброс {param.Title}");
            param.ResetToDefault();
            vm.CommitGesture($"Сброс {param.Title}");
        }
        else
        {
            param.ResetToDefault();
        }

        e.Handled = true;
    }

    private void OnValueReadoutPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        if (sender is not Border { DataContext: ParamViewModel param, Parent: Panel panel } readout)
            return;

        TextBox? editor = panel.Children.OfType<TextBox>().FirstOrDefault();
        if (editor is null)
            return;

        if (_activeValueEditor is not null && !ReferenceEquals(_activeValueEditor, editor))
            CommitValueEditor(_activeValueEditor, commit: true);

        _activeValueEditor = editor;
        editor.Text = param.FormatEditableValue();
        readout.IsVisible = false;
        editor.IsVisible = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (editor.IsVisible)
            {
                editor.Focus();
                editor.SelectAll();
            }
        }, DispatcherPriority.Input);
        e.Handled = true;
    }

    private void OnValueEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox editor)
            return;

        if (e.Key is Key.Enter or Key.Return)
        {
            CommitValueEditor(editor, commit: true);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CommitValueEditor(editor, commit: false);
            e.Handled = true;
        }
    }

    private void OnValueEditorLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox editor)
            CommitValueEditor(editor, commit: true);
    }

    private void CommitValueEditor(TextBox editor, bool commit)
    {
        if (!editor.IsVisible)
            return;

        // Flip visibility before moving focus/updating properties so re-entrant LostFocus exits immediately.
        editor.IsVisible = false;
        if (ReferenceEquals(_activeValueEditor, editor))
            _activeValueEditor = null;

        if (editor.Parent is Panel panel)
        {
            Border? readout = panel.Children.OfType<Border>().FirstOrDefault();
            if (readout is not null)
                readout.IsVisible = true;
        }

        if (!commit || editor.DataContext is not ParamViewModel param)
            return;

        if (!_pointerGestureActive && DataContext is NodeParamsViewModel vm)
        {
            vm.BeginGesture($"Ввод {param.Title}");
            if (param.TrySetValueFromText(editor.Text))
                vm.CommitGesture($"Ввод {param.Title}");
            else
                vm.CancelGesture();
        }
        else
        {
            param.TrySetValueFromText(editor.Text);
        }
    }

    private static bool IsDescendantOf(Visual? visual, Visual ancestor)
    {
        while (visual is not null)
        {
            if (ReferenceEquals(visual, ancestor))
                return true;
            visual = visual.GetVisualParent();
        }

        return false;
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
            if (visual is ParamSlider or Slider or ColorPickerControl or GradientEditorControl or SpectrumRangeControl)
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
