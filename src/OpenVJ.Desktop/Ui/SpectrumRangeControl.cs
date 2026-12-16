using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using OpenVJ.Audio;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Live smooth spectrum curve with an amber draggable frequency-range window (two handles). Dragging either
/// handle moves the matching bound of the selected range; the report/edit side is done through <see cref="Low"/>
/// and <see cref="High"/> two-way bindings.
/// </summary>
public sealed class SpectrumRangeControl : Avalonia.Controls.Control
{
    /// <summary>Minimum displayed level on the curve: -48 dBFS-equivalent relative to full band scale.</summary>
    private const double DisplayFloorDb = -48d;

    /// <summary>Minimum width of the selected window in normalized 0..1 log-frequency units.</summary>
    public const double MinSpan = 0.02;

    private const double PadX = 10;
    private const double PadTop = 10;
    private const double PadBottom = 10;

    private static readonly IBrush BackgroundBrush = new SolidColorBrush(Color.Parse("#0A0F0F"));
    private static readonly IPen BorderPen = new Pen(new SolidColorBrush(Color.Parse("#223432")), 1);
    private static readonly IPen GridPen = new Pen(new SolidColorBrush(Color.Parse("#162222")), 1);
    private static readonly IBrush SelectionBrush = new SolidColorBrush(Color.Parse("#22E2B74F"));
    private static readonly IBrush CurveFillBrush = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.Parse("#55E2B74F"), 0),
            new GradientStop(Color.Parse("#0BE2B74F"), 1),
        },
    };
    private static readonly IPen CurvePen = new Pen(new SolidColorBrush(Color.Parse("#E2B74F")), 2, lineCap: PenLineCap.Round);
    private static readonly IPen RangeLinePen = new Pen(new SolidColorBrush(Color.Parse("#CCE2B74F")), 1.5);
    private static readonly IBrush HandleBrush = new SolidColorBrush(Color.Parse("#FFE9B8"));
    private static readonly IPen HandlePen = new Pen(new SolidColorBrush(Color.Parse("#39362E")), 1);
    private static readonly IPen FocusPen = new Pen(new SolidColorBrush(Color.Parse("#7DE8DC")), 1);

    public static readonly StyledProperty<double> LowProperty =
        AvaloniaProperty.Register<SpectrumRangeControl, double>(
            nameof(Low), 2d / BandLayout.BandCount, defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<double> HighProperty =
        AvaloniaProperty.Register<SpectrumRangeControl, double>(
            nameof(High), 5d / BandLayout.BandCount, defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<IReadOnlyList<float>?> BandsProperty =
        AvaloniaProperty.Register<SpectrumRangeControl, IReadOnlyList<float>?>(nameof(Bands));

    private bool _dragging;
    private bool _draggingLow;

    static SpectrumRangeControl()
    {
        AffectsRender<SpectrumRangeControl>(LowProperty, HighProperty, BandsProperty);
    }

    public SpectrumRangeControl()
    {
        Height = 96;
        Focusable = true;
        Cursor = new Cursor(StandardCursorType.Hand);
        GotFocus += (_, _) => InvalidateVisual();
        LostFocus += (_, _) => InvalidateVisual();
    }

    public double Low { get => GetValue(LowProperty); set => SetValue(LowProperty, value); }

    public double High { get => GetValue(HighProperty); set => SetValue(HighProperty, value); }

    public IReadOnlyList<float>? Bands { get => GetValue(BandsProperty); set => SetValue(BandsProperty, value); }

    public override void Render(DrawingContext context)
    {
        double width = Bounds.Width;
        double height = Bounds.Height;
        if (width <= 0 || height <= 0)
            return;

        Rect frame = new(0.5, 0.5, Math.Max(0, width - 1), Math.Max(0, height - 1));
        context.DrawRectangle(BackgroundBrush, BorderPen, frame);

        double plotLeft = PadX;
        double plotRight = width - PadX;
        double plotTop = PadTop;
        double plotBottom = Math.Max(plotTop + 1, height - PadBottom);
        double plotWidth = Math.Max(1, plotRight - plotLeft);
        double plotHeight = Math.Max(1, plotBottom - plotTop);

        // Subtle horizontal guides at 25/50/75% plus the baseline.
        for (int guide = 1; guide <= 3; guide++)
        {
            double y = plotBottom - plotHeight * guide / 4d;
            context.DrawLine(GridPen, new Point(plotLeft, y), new Point(plotRight, y));
        }

        context.DrawLine(GridPen, new Point(plotLeft, plotBottom), new Point(plotRight, plotBottom));

        double low = double.IsFinite(Low) ? Math.Clamp(Low, 0d, 1d) : 0d;
        double high = double.IsFinite(High) ? Math.Clamp(High, 0d, 1d) : 1d;
        if (high < low)
            (low, high) = (high, low);
        double lowX = ValueToX(low, width);
        double highX = ValueToX(high, width);

        IReadOnlyList<float>? bands = Bands;
        int bandCount = bands is { Count: > 0 } ? bands.Count : BandLayout.BandCount;
        // Band i occupies [i/bandCount, (i+1)/bandCount] of the log-frequency axis; plot each band at its
        // centre and mirror the first/last band on the edges so the curve spans the full draggable range.
        int count = bandCount + 2;
        Point[] points = new Point[count];
        for (int i = 0; i < count; i++)
        {
            double position;
            int bandIndex;
            if (i == 0)
            {
                position = 0d;
                bandIndex = 0;
            }
            else if (i == count - 1)
            {
                position = 1d;
                bandIndex = bandCount - 1;
            }
            else
            {
                bandIndex = i - 1;
                position = (bandIndex + 0.5d) / bandCount;
            }

            float sourceValue = bands is not null && bandIndex < bands.Count && float.IsFinite(bands[bandIndex])
                ? bands[bandIndex]
                : 0f;
            // The analyzer publishes linear levels relative to the loudest band; plotting them on a dB scale
            // keeps quieter high-frequency bands visible instead of pinning them to the baseline.
            double normalized = ToDisplayLevel(sourceValue);
            double x = plotLeft + plotWidth * position;
            double y = plotBottom - normalized * plotHeight;
            points[i] = new Point(x, y);
        }

        if (highX > lowX)
            context.FillRectangle(SelectionBrush, new Rect(lowX, plotTop, highX - lowX, plotHeight));

        StreamGeometry fill = BuildCurveGeometry(points, plotBottom, closed: true);
        context.DrawGeometry(CurveFillBrush, null, fill);
        StreamGeometry stroke = BuildCurveGeometry(points, plotBottom, closed: false);
        context.DrawGeometry(null, CurvePen, stroke);

        DrawHandle(context, lowX, plotTop, plotBottom);
        DrawHandle(context, highX, plotTop, plotBottom);

        if (IsFocused)
            context.DrawRectangle(null, FocusPen, frame);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        double x = e.GetPosition(this).X;
        double lowX = ValueToX(Math.Clamp(Low, 0d, 1d), Bounds.Width);
        double highX = ValueToX(Math.Clamp(High, 0d, 1d), Bounds.Width);
        double distLow = Math.Abs(x - lowX);
        double distHigh = Math.Abs(x - highX);
        _draggingLow = x < lowX || (distLow <= distHigh && x <= highX);
        _dragging = true;
        e.Pointer.Capture(this);
        Focus();
        UpdateDraggedHandle(x);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging)
            return;

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _dragging = false;
            return;
        }

        UpdateDraggedHandle(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging)
            return;

        _dragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragging = false;
    }

    private void UpdateDraggedHandle(double x)
    {
        double value = XToValue(x, Bounds.Width);
        if (_draggingLow)
        {
            double high = double.IsFinite(High) ? Math.Clamp(High, MinSpan, 1d) : 1d;
            double low = Math.Clamp(value, 0d, Math.Max(0d, high - MinSpan));
            SetCurrentValue(LowProperty, low);
        }
        else
        {
            double low = double.IsFinite(Low) ? Math.Clamp(Low, 0d, 1d - MinSpan) : 0d;
            double high = Math.Clamp(value, low + MinSpan, 1d);
            SetCurrentValue(HighProperty, high);
        }
    }

    private static void DrawHandle(DrawingContext context, double x, double top, double bottom)
    {
        context.DrawLine(RangeLinePen, new Point(x, top), new Point(x, bottom));
        context.DrawRectangle(HandleBrush, HandlePen, new Rect(x - 4, top - 4, 8, 5));
        context.DrawRectangle(HandleBrush, HandlePen, new Rect(x - 4, bottom - 1, 8, 5));
    }

    private static StreamGeometry BuildCurveGeometry(Point[] points, double baseline, bool closed)
    {
        StreamGeometry geometry = new();
        using StreamGeometryContext g = geometry.Open();
        if (closed)
        {
            g.BeginFigure(new Point(points[0].X, baseline), isFilled: true);
            g.LineTo(points[0]);
        }
        else
        {
            g.BeginFigure(points[0], isFilled: false);
        }

        int count = points.Length;
        for (int i = 0; i < count - 1; i++)
        {
            Point p0 = i == 0 ? points[0] : points[i - 1];
            Point p1 = points[i];
            Point p2 = points[i + 1];
            Point p3 = i + 2 < count ? points[i + 2] : points[count - 1];
            double c1x = Math.Clamp(p1.X + (p2.X - p0.X) / 6d, p1.X, p2.X);
            double c1y = Math.Clamp(p1.Y + (p2.Y - p0.Y) / 6d, PadTop, baseline);
            double c2x = Math.Clamp(p2.X - (p3.X - p1.X) / 6d, p1.X, p2.X);
            double c2y = Math.Clamp(p2.Y - (p3.Y - p1.Y) / 6d, PadTop, baseline);
            g.CubicBezierTo(new Point(c1x, c1y), new Point(c2x, c2y), p2);
        }

        if (closed)
        {
            g.LineTo(new Point(points[count - 1].X, baseline));
            g.EndFigure(isClosed: true);
        }
        else
        {
            g.EndFigure(isClosed: false);
        }

        return geometry;
    }

    /// <summary>[Query] Maps a linear band level (0..1 relative to the loudest band) onto the curve's dB display scale.</summary>
    internal static double ToDisplayLevel(float value)
    {
        if (!float.IsFinite(value) || value <= 0f)
            return 0d;

        double db = 20d * Math.Log10(Math.Min(value, 1d));
        return Math.Clamp((db - DisplayFloorDb) / -DisplayFloorDb, 0d, 1d);
    }

    /// <summary>[Query] Normalized range value for an X coordinate inside the control.</summary>
    internal static double XToValue(double x, double width)
    {
        double plotWidth = Math.Max(1d, width - PadX * 2);
        return Math.Clamp((x - PadX) / plotWidth, 0d, 1d);
    }

    /// <summary>[Query] X coordinate for a normalized range value inside the control.</summary>
    internal static double ValueToX(double value, double width)
    {
        double plotWidth = Math.Max(1d, width - PadX * 2);
        return PadX + Math.Clamp(value, 0d, 1d) * plotWidth;
    }
}
