using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using System.Windows.Input;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Hairline parameter fader with the modulation band drawn on the track. The stock Avalonia slider
/// cannot show a range behind its thumb, and the inspector needs the same visual language the mockup
/// fixed: 2 px track, square thumb, band + end ticks, a cream live marker. Pointer and keyboard edit
/// <see cref="Value"/>; the view model still clamps and sends the frame command.
/// </summary>
public sealed class ParamSlider : Avalonia.Controls.Control
{
    private const double TrackInset = 4.5;
    private const double TrackHeight = 2;
    private const double HeightPx = 22;

    private static readonly IBrush TrackBrush = new SolidColorBrush(Color.Parse("#2B2B27"));
    private static readonly IBrush BaseBrush = new SolidColorBrush(Color.Parse("#47463F"));
    private static readonly IBrush BandBrush = new SolidColorBrush(Color.Parse("#1FE2B74F"));
    private static readonly IPen BandLinePen = new Pen(new SolidColorBrush(Color.Parse("#61F0D089")), 1);
    private static readonly IPen TickPen = new Pen(new SolidColorBrush(Color.Parse("#80F0D089")), 1);
    private static readonly IPen ClipTickPen = new Pen(new SolidColorBrush(Color.Parse("#CCFFEFC9")), 2);
    private static readonly IBrush LiveBrush = new SolidColorBrush(Color.Parse("#FFEFC9"));
    private static readonly IPen LivePen = new Pen(new SolidColorBrush(Color.Parse("#FFEFC9")), 1);
    private static readonly IBrush ThumbBrush = new SolidColorBrush(Color.Parse("#EDE9DD"));
    private static readonly IPen ThumbPen = new Pen(new SolidColorBrush(Color.Parse("#39362E")), 1);
    private static readonly IPen FocusPen = new Pen(new SolidColorBrush(Color.Parse("#7DE8DC")), 1);

    public static readonly StyledProperty<double> MinimumProperty =
        AvaloniaProperty.Register<ParamSlider, double>(nameof(Minimum));

    public static readonly StyledProperty<double> MaximumProperty =
        AvaloniaProperty.Register<ParamSlider, double>(nameof(Maximum), 1);

    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<ParamSlider, double>(nameof(Value), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<double> StepProperty =
        AvaloniaProperty.Register<ParamSlider, double>(nameof(Step));

    public static readonly StyledProperty<double> BandLoProperty =
        AvaloniaProperty.Register<ParamSlider, double>(nameof(BandLo), double.NaN);

    public static readonly StyledProperty<double> BandHiProperty =
        AvaloniaProperty.Register<ParamSlider, double>(nameof(BandHi), double.NaN);

    public static readonly StyledProperty<double> LiveValueProperty =
        AvaloniaProperty.Register<ParamSlider, double>(nameof(LiveValue), double.NaN);

    public static readonly StyledProperty<bool> ClipHighProperty =
        AvaloniaProperty.Register<ParamSlider, bool>(nameof(ClipHigh));

    public static readonly StyledProperty<ICommand?> BandEdgeChangedCommandProperty =
        AvaloniaProperty.Register<ParamSlider, ICommand?>(nameof(BandEdgeChangedCommand));

    public static readonly StyledProperty<ICommand?> ResetCommandProperty =
        AvaloniaProperty.Register<ParamSlider, ICommand?>(nameof(ResetCommand));

    private bool _dragging;
    private int _draggingBandEdge;

    static ParamSlider()
    {
        AffectsRender<ParamSlider>(MinimumProperty, MaximumProperty, ValueProperty, StepProperty,
            BandLoProperty, BandHiProperty, LiveValueProperty, ClipHighProperty);
    }

    public ParamSlider()
    {
        Focusable = true;
        Height = HeightPx;
        Cursor = new Cursor(StandardCursorType.Hand);
        GotFocus += (_, _) => InvalidateVisual();
        LostFocus += (_, _) => InvalidateVisual();
    }

    public double Minimum { get => GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }

    public double Maximum { get => GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }

    public double Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }

    public double Step { get => GetValue(StepProperty); set => SetValue(StepProperty, value); }

    /// <summary>Lower reachable value from the active modulation routes, or NaN when none applies.</summary>
    public double BandLo { get => GetValue(BandLoProperty); set => SetValue(BandLoProperty, value); }

    /// <summary>Upper reachable value from the active modulation routes, or NaN when none applies.</summary>
    public double BandHi { get => GetValue(BandHiProperty); set => SetValue(BandHiProperty, value); }

    /// <summary>Current modulated value, or NaN when no route is live.</summary>
    public double LiveValue { get => GetValue(LiveValueProperty); set => SetValue(LiveValueProperty, value); }

    /// <summary>True when a route asks for more than the declaration allows: the high tick doubles.</summary>
    public bool ClipHigh { get => GetValue(ClipHighProperty); set => SetValue(ClipHighProperty, value); }

    /// <summary>[Command] Receives a dragged band edge as <see cref="BandEdgeChange"/>.</summary>
    public ICommand? BandEdgeChangedCommand
    {
        get => GetValue(BandEdgeChangedCommandProperty);
        set => SetValue(BandEdgeChangedCommandProperty, value);
    }

    /// <summary>[Command] Invoked on LMB double-click to reset this parameter to its declared default.</summary>
    public ICommand? ResetCommand
    {
        get => GetValue(ResetCommandProperty);
        set => SetValue(ResetCommandProperty, value);
    }

    /// <summary>One band-edge drag step: low/high flag plus the bound in parameter units.</summary>
    public readonly record struct BandEdgeChange(bool IsLow, double Value);

    public override void Render(DrawingContext context)
    {
        double width = Bounds.Width;
        double height = Bounds.Height;
        if (width <= 0 || height <= 0)
            return;

        double centerY = height / 2;
        double left = TrackInset;
        double right = width - TrackInset;

        context.FillRectangle(TrackBrush, new Rect(left, centerY - TrackHeight / 2, Math.Max(0, right - left), TrackHeight));

        double valueX = ValueToX(Value, Minimum, Maximum, width);
        if (double.IsFinite(valueX))
            context.FillRectangle(BaseBrush, new Rect(left, centerY - TrackHeight / 2, Math.Max(0, valueX - left), TrackHeight));

        double lo = ValueToX(BandLo, Minimum, Maximum, width);
        double hi = ValueToX(BandHi, Minimum, Maximum, width);
        if (double.IsFinite(lo) && double.IsFinite(hi) && hi - lo > 0.01)
        {
            context.FillRectangle(BandBrush, new Rect(lo, centerY - 4, hi - lo, 8));
            context.DrawLine(BandLinePen, new Point(lo, centerY - 5), new Point(hi, centerY - 5));
            context.DrawLine(BandLinePen, new Point(lo, centerY + 5), new Point(hi, centerY + 5));
            context.DrawLine(TickPen, new Point(lo, centerY - 7), new Point(lo, centerY + 7));
            context.DrawLine(ClipHigh ? ClipTickPen : TickPen, new Point(hi, centerY - 7), new Point(hi, centerY + 7));
        }

        double liveX = ValueToX(LiveValue, Minimum, Maximum, width);
        if (double.IsFinite(liveX))
        {
            context.DrawLine(LivePen, new Point(liveX, centerY - 7), new Point(liveX, centerY + 7));
            context.DrawEllipse(LiveBrush, null, new Point(liveX, centerY - 7), 2.5, 2.5);
        }

        if (double.IsFinite(valueX))
            context.DrawRectangle(ThumbBrush, ThumbPen, new Rect(valueX - 4.5, centerY - 7, 9, 14));

        if (IsFocused)
            context.DrawRectangle(null, FocusPen, new Rect(0.5, 0.5, Math.Max(0, width - 1), Math.Max(0, height - 1)));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        if (e.ClickCount == 2 && ResetCommand is { } reset && reset.CanExecute(null))
        {
            _dragging = false;
            _draggingBandEdge = 0;
            e.Pointer.Capture(null);
            Focus();
            reset.Execute(null);
            e.Handled = true;
            return;
        }

        double x = e.GetPosition(this).X;
        double valueX = ValueToX(Value, Minimum, Maximum, Bounds.Width);
        int edge = BandEdgeChangedCommand is null ? 0 : HitBandEdge(x,
            ValueToX(BandLo, Minimum, Maximum, Bounds.Width),
            ValueToX(BandHi, Minimum, Maximum, Bounds.Width),
            valueX);
        if (edge != 0)
        {
            _draggingBandEdge = edge;
            e.Pointer.Capture(this);
            Focus();
            BandEdgeChangedCommand!.Execute(new BandEdgeChange(edge < 0,
                XToValue(x, Minimum, Maximum, Bounds.Width)));
            e.Handled = true;
            return;
        }

        _dragging = true;
        e.Pointer.Capture(this);
        Focus();
        SetValueFromX(x);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_draggingBandEdge != 0)
        {
            BandEdgeChangedCommand?.Execute(new BandEdgeChange(_draggingBandEdge < 0,
                XToValue(e.GetPosition(this).X, Minimum, Maximum, Bounds.Width)));
            e.Handled = true;
            return;
        }

        if (!_dragging)
            return;

        SetValueFromX(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _dragging = false;
        _draggingBandEdge = 0;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragging = false;
        _draggingBandEdge = 0;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        double step = Step > 0 ? Step : Math.Max(1e-6, (Maximum - Minimum) / 100);
        double next = e.Key switch
        {
            Key.Left or Key.Down => Value - step,
            Key.Right or Key.Up => Value + step,
            Key.Home => Minimum,
            Key.End => Maximum,
            _ => double.NaN,
        };

        if (!double.IsFinite(next))
            return;

        SetCurrentValue(ValueProperty, SnapToStep(next, Minimum, Maximum, Step));
        e.Handled = true;
    }

    private void SetValueFromX(double x)
        => SetCurrentValue(ValueProperty, SnapToStep(XToValue(x, Minimum, Maximum, Bounds.Width), Minimum, Maximum, Step));

    /// <summary>[Query] Snaps <paramref name="value"/> to the declared <paramref name="step"/> above <paramref name="min"/>.</summary>
    internal static double SnapToStep(double value, double min, double max, double step)
    {
        double clamped = Math.Clamp(value, min, max);
        if (!double.IsFinite(step) || step <= 0d)
            return clamped;

        double steps = Math.Round((clamped - min) / step);
        int digits = ParamFormat.DigitsOf(step);
        double snapped = Math.Round(min + steps * step, digits, MidpointRounding.AwayFromZero);
        return Math.Clamp(snapped, min, max);
    }

    /// <summary>[Query] True when the pointer is on the parameter thumb rather than a band tick.</summary>
    internal static bool PrefersValue(double x, double valueX, double halfWidth = 8)
        => double.IsFinite(valueX) && Math.Abs(x - valueX) <= halfWidth;

    /// <summary>[Query] -1 for the low band tick, +1 for the high tick, 0 when the pointer misses both or is closer to the value thumb.</summary>
    internal static int HitBandEdge(double x, double loX, double hiX, double valueX = double.NaN, double tolerance = 6)
    {
        if (!double.IsFinite(x) || PrefersValue(x, valueX))
            return 0;

        double thumbDist = double.IsFinite(valueX) ? Math.Abs(x - valueX) : double.PositiveInfinity;
        double loDist = double.IsFinite(loX) ? Math.Abs(x - loX) : double.PositiveInfinity;
        double hiDist = double.IsFinite(hiX) ? Math.Abs(x - hiX) : double.PositiveInfinity;
        if (loDist <= tolerance && loDist <= hiDist && loDist < thumbDist)
            return -1;
        if (hiDist <= tolerance && hiDist < thumbDist)
            return 1;
        return 0;
    }

    /// <summary>[Query] Value position inside the inset track; NaN for a missing value or a degenerate range.</summary>
    internal static double ValueToX(double value, double min, double max, double width)
    {
        double span = max - min;
        if (!(span > 0) || !double.IsFinite(value))
            return double.NaN;

        double t = Math.Clamp((value - min) / span, 0, 1);
        return TrackInset + t * Math.Max(0, width - 2 * TrackInset);
    }

    /// <summary>[Query] Pointer position mapped back into the declared range, clamped to the ends.</summary>
    internal static double XToValue(double x, double min, double max, double width)
    {
        double usable = Math.Max(1e-6, width - 2 * TrackInset);
        double t = Math.Clamp((x - TrackInset) / usable, 0, 1);
        return min + t * (max - min);
    }
}
