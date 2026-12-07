using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using OpenVJ.Plugin.Contract;
using AvaloniaGradientStop = Avalonia.Media.GradientStop;
using ContractGradientStop = OpenVJ.Plugin.Contract.GradientStop;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Interactive 2..8-stop gradient editor with Smooth/Step mode, 1-click starter palettes, stop dragging,
/// insertion by bar click, removal (right-click or button), and embedded <see cref="ColorPickerControl"/>.
/// </summary>
public sealed partial class GradientEditorControl : UserControl
{
    public static readonly StyledProperty<GradientValue> GradientProperty =
        AvaloniaProperty.Register<GradientEditorControl, GradientValue>(
            nameof(Gradient),
            GradientPresets.Thermal,
            defaultBindingMode: BindingMode.TwoWay);

    private int _selectedIndex;
    private int _draggingIndex = -1;
    private bool _syncing;
    private bool _pushing;

    public GradientEditorControl()
    {
        InitializeComponent();

        GradientTrack.PointerPressed += OnTrackPressed;
        StopMarkerCanvas.SizeChanged += (_, _) => RenderAll();
        PointerMoved += OnControlPointerMoved;
        PointerReleased += OnControlPointerReleased;
        PointerCaptureLost += (_, _) => _draggingIndex = -1;

        StepCheckBox.IsCheckedChanged += OnStepChanged;
        RemoveStopButton.Click += OnRemoveStopClicked;
        StopColorPicker.PropertyChanged += OnStopColorPropertyChanged;

        BuildPaletteChips();
        RenderAll();
    }

    public GradientValue Gradient
    {
        get => GetValue(GradientProperty);
        set => SetValue(GradientProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (_pushing)
            return;

        if (change.Property == GradientProperty)
            RenderAll();
    }

    private void BuildPaletteChips()
    {
        PaletteChips.Children.Clear();
        foreach ((string _, string title, GradientValue preset) in GradientPresets.All)
        {
            Button chip = new() { Content = title };
            chip.Classes.Add("paletteChip");
            chip.Click += (_, _) =>
            {
                _selectedIndex = 0;
                CommitGradient(preset);
            };
            PaletteChips.Children.Add(chip);
        }
    }

    private void OnTrackPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(GradientTrack).Properties.IsLeftButtonPressed)
            return;

        GradientValue current = Gradient ?? GradientPresets.Thermal;
        if (current.Stops.Count >= GradientValue.MaxStops)
            return;

        double width = Math.Max(1d, GradientTrack.Bounds.Width);
        float pos = (float)Math.Clamp(e.GetPosition(GradientTrack).X / width, 0d, 1d);
        (float r, float g, float b, float a) = current.Evaluate(pos);
        ContractGradientStop added = new(pos, r, g, b, a);

        List<ContractGradientStop> next = [.. current.Stops, added];
        GradientValue updated = GradientValue.Create(next, current.StepInterpolation);
        _selectedIndex = IndexOfClosestStop(updated.Stops, added);
        CommitGradient(updated);
        e.Handled = true;
    }

    private void OnMarkerPressed(int index, PointerPressedEventArgs e)
    {
        GradientValue current = Gradient ?? GradientPresets.Thermal;
        var props = e.GetCurrentPoint(StopMarkerCanvas).Properties;
        if (props.IsRightButtonPressed)
        {
            RemoveStopAt(index);
            e.Handled = true;
            return;
        }

        if (!props.IsLeftButtonPressed)
            return;

        _selectedIndex = Math.Clamp(index, 0, current.Stops.Count - 1);
        _draggingIndex = _selectedIndex;
        e.Pointer.Capture(this);
        RenderAll();
        e.Handled = true;
    }

    private void OnControlPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_draggingIndex < 0)
            return;

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _draggingIndex = -1;
            return;
        }

        GradientValue current = Gradient ?? GradientPresets.Thermal;
        if ((uint)_draggingIndex >= (uint)current.Stops.Count)
            return;

        double width = Math.Max(1d, StopMarkerCanvas.Bounds.Width);
        float pos = (float)Math.Clamp(e.GetPosition(StopMarkerCanvas).X / width, 0d, 1d);
        ContractGradientStop target = current.Stops[_draggingIndex] with { Position = pos };
        List<ContractGradientStop> edited = [.. current.Stops];
        edited[_draggingIndex] = target;

        GradientValue updated = GradientValue.Create(edited, current.StepInterpolation);
        _draggingIndex = IndexOfClosestStop(updated.Stops, target);
        _selectedIndex = _draggingIndex;
        CommitGradient(updated);
    }

    private void OnControlPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggingIndex < 0)
            return;
        _draggingIndex = -1;
        e.Pointer.Capture(null);
    }

    private void OnStepChanged(object? sender, RoutedEventArgs e)
    {
        if (_syncing)
            return;

        GradientValue current = Gradient ?? GradientPresets.Thermal;
        bool step = StepCheckBox.IsChecked == true;
        if (current.StepInterpolation == step)
            return;

        CommitGradient(GradientValue.Create(current.Stops, step));
    }

    private void OnRemoveStopClicked(object? sender, RoutedEventArgs e)
        => RemoveStopAt(_selectedIndex);

    private void OnStopColorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (_syncing)
            return;
        if (e.Property != ColorPickerControl.ColorRProperty
            && e.Property != ColorPickerControl.ColorGProperty
            && e.Property != ColorPickerControl.ColorBProperty
            && e.Property != ColorPickerControl.ColorAProperty)
        {
            return;
        }

        GradientValue current = Gradient ?? GradientPresets.Thermal;
        if (current.Stops.Count == 0)
            return;

        int idx = Math.Clamp(_selectedIndex, 0, current.Stops.Count - 1);
        ContractGradientStop s = current.Stops[idx];
        ContractGradientStop updatedStop = new(
            s.Position,
            StopColorPicker.ColorR,
            StopColorPicker.ColorG,
            StopColorPicker.ColorB,
            StopColorPicker.ColorA);
        if (updatedStop == s)
            return;

        List<ContractGradientStop> stops = [.. current.Stops];
        stops[idx] = updatedStop;
        CommitGradient(GradientValue.Create(stops, current.StepInterpolation));
    }

    private void RemoveStopAt(int index)
    {
        GradientValue current = Gradient ?? GradientPresets.Thermal;
        if (current.Stops.Count <= GradientValue.MinStops || (uint)index >= (uint)current.Stops.Count)
            return;

        List<ContractGradientStop> next = [.. current.Stops];
        next.RemoveAt(index);
        _selectedIndex = Math.Clamp(index - 1, 0, next.Count - 1);
        CommitGradient(GradientValue.Create(next, current.StepInterpolation));
    }

    private void CommitGradient(GradientValue value)
    {
        _pushing = true;
        try
        {
            SetCurrentValue(GradientProperty, value);
        }
        finally
        {
            _pushing = false;
        }
        RenderAll();
    }

    private void RenderAll()
    {
        GradientValue grad = Gradient ?? GradientPresets.Thermal;
        int selected = Math.Clamp(_selectedIndex, 0, Math.Max(0, grad.Stops.Count - 1));
        _selectedIndex = selected;

        _syncing = true;
        try
        {
            StepCheckBox.IsChecked = grad.StepInterpolation;
            RemoveStopButton.IsEnabled = grad.Stops.Count > GradientValue.MinStops;

            if (grad.Stops.Count > 0)
            {
                ContractGradientStop s = grad.Stops[selected];
                StopInfoText.Text = string.Create(CultureInfo.InvariantCulture,
                    $"Стоп {selected + 1}/{grad.Stops.Count}: {Math.Round(s.Position * 100f)}%");
                StopColorPicker.ColorR = s.R;
                StopColorPicker.ColorG = s.G;
                StopColorPicker.ColorB = s.B;
                StopColorPicker.ColorA = s.A;
            }
        }
        finally
        {
            _syncing = false;
        }

        GradientStops brushStops = new();
        for (int i = 0; i < grad.Stops.Count; i++)
        {
            ContractGradientStop s = grad.Stops[i];
            if (grad.StepInterpolation && i > 0)
            {
                ContractGradientStop prev = grad.Stops[i - 1];
                brushStops.Add(new AvaloniaGradientStop(ToColor(prev), Math.Max(prev.Position, s.Position - 0.001)));
            }
            brushStops.Add(new AvaloniaGradientStop(ToColor(s), s.Position));
        }

        GradientFill.Background = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops = brushStops,
        };

        StopMarkerCanvas.Children.Clear();
        double trackWidth = Math.Max(1d, StopMarkerCanvas.Bounds.Width);
        for (int i = 0; i < grad.Stops.Count; i++)
        {
            int idx = i;
            ContractGradientStop s = grad.Stops[i];
            bool isSelected = i == selected;
            Border thumb = new()
            {
                Width = 10,
                Height = 12,
                CornerRadius = new CornerRadius(2),
                BorderThickness = new Thickness(isSelected ? 1.5 : 1),
                BorderBrush = new SolidColorBrush(Color.Parse(isSelected ? "#4FD1C5" : "#E8E8E8")),
                Background = new SolidColorBrush(ToColor(s)),
                Cursor = new Cursor(StandardCursorType.SizeWestEast),
            };
            Canvas.SetLeft(thumb, Math.Clamp(s.Position * trackWidth, 0d, trackWidth) - 5d);
            Canvas.SetTop(thumb, 1d);
            thumb.PointerPressed += (_, e) => OnMarkerPressed(idx, e);
            StopMarkerCanvas.Children.Add(thumb);
        }
    }

    private static Color ToColor(ContractGradientStop stop) => Color.FromArgb(
        (byte)Math.Clamp(Math.Round(stop.A * 255f), 0, 255),
        (byte)Math.Clamp(Math.Round(stop.R * 255f), 0, 255),
        (byte)Math.Clamp(Math.Round(stop.G * 255f), 0, 255),
        (byte)Math.Clamp(Math.Round(stop.B * 255f), 0, 255));

    private static int IndexOfClosestStop(IReadOnlyList<ContractGradientStop> stops, ContractGradientStop target)
    {
        for (int i = 0; i < stops.Count; i++)
        {
            if (stops[i] == target)
                return i;
        }

        int best = 0;
        float bestDist = float.MaxValue;
        for (int i = 0; i < stops.Count; i++)
        {
            float d = MathF.Abs(stops[i].Position - target.Position);
            if (d < bestDist)
            {
                bestDist = d;
                best = i;
            }
        }
        return best;
    }
}
