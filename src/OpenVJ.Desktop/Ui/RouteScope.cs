using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Mini oscilloscope for one modulation route: the routed signal (after Window and Remap) with the raw
/// source shape as a faded dashed ghost. One series, no grid or legend; the accent carries the domain
/// (teal for signal sources, amber for audio).
/// </summary>
public sealed class RouteScope : Avalonia.Controls.Control
{
    private const double Pad = 5;
    private const double HeightPx = 40;

    private static readonly IPen BaselinePen = new Pen(new SolidColorBrush(Color.Parse("#2A2418")), 1);
    private static readonly IBrush DotBrush = new SolidColorBrush(Color.Parse("#FFEFC9"));

    public static readonly StyledProperty<IReadOnlyList<float>?> SamplesProperty =
        AvaloniaProperty.Register<RouteScope, IReadOnlyList<float>?>(nameof(Samples));

    public static readonly StyledProperty<IReadOnlyList<float>?> RawSamplesProperty =
        AvaloniaProperty.Register<RouteScope, IReadOnlyList<float>?>(nameof(RawSamples));

    public static readonly StyledProperty<Color> AccentProperty =
        AvaloniaProperty.Register<RouteScope, Color>(nameof(Accent), Color.Parse("#4FD1C5"));

    public static readonly StyledProperty<bool> MutedProperty =
        AvaloniaProperty.Register<RouteScope, bool>(nameof(Muted));

    static RouteScope()
    {
        AffectsRender<RouteScope>(SamplesProperty, RawSamplesProperty, AccentProperty, MutedProperty);
    }

    public RouteScope() => Height = HeightPx;

    public IReadOnlyList<float>? Samples { get => GetValue(SamplesProperty); set => SetValue(SamplesProperty, value); }

    public IReadOnlyList<float>? RawSamples { get => GetValue(RawSamplesProperty); set => SetValue(RawSamplesProperty, value); }

    public Color Accent { get => GetValue(AccentProperty); set => SetValue(AccentProperty, value); }

    public bool Muted { get => GetValue(MutedProperty); set => SetValue(MutedProperty, value); }

    public override void Render(DrawingContext context)
    {
        double width = Bounds.Width;
        double height = Bounds.Height;
        if (width <= 0 || height <= 0)
            return;

        context.DrawLine(BaselinePen, new Point(0, height - Pad), new Point(width, height - Pad));
        if (Muted)
            return;

        IReadOnlyList<float>? raw = RawSamples;
        if (raw is { Count: > 1 })
        {
            IPen ghost = new Pen(new SolidColorBrush(Accent, 0.28), 1, new DashStyle([2, 3], 0));
            DrawTrace(context, BuildPoints(raw, width, height, Pad), ghost);
        }

        IReadOnlyList<float>? samples = Samples;
        if (samples is not { Count: > 0 })
            return;

        IReadOnlyList<Point> points = BuildPoints(samples, width, height, Pad);
        IPen pen = new Pen(new SolidColorBrush(Accent), 1.3);
        if (points.Count > 1)
        {
            StreamGeometry fill = new();
            using (StreamGeometryContext geometry = fill.Open())
            {
                geometry.BeginFigure(new Point(points[0].X, height - Pad), isFilled: true);
                for (int i = 0; i < points.Count; i++)
                    geometry.LineTo(points[i]);
                geometry.LineTo(new Point(points[^1].X, height - Pad));
                geometry.EndFigure(isClosed: true);
            }

            context.DrawGeometry(new SolidColorBrush(Accent, 0.07), null, fill);
        }

        DrawTrace(context, points, pen);
        context.DrawEllipse(DotBrush, null, points[^1], 2.0, 2.0);
    }

    private static void DrawTrace(DrawingContext context, IReadOnlyList<Point> points, IPen pen)
    {
        if (points.Count < 2)
            return;

        StreamGeometry geometry = new();
        using (StreamGeometryContext trace = geometry.Open())
        {
            trace.BeginFigure(points[0], isFilled: false);
            for (int i = 1; i < points.Count; i++)
                trace.LineTo(points[i]);
            trace.EndFigure(isClosed: false);
        }

        context.DrawGeometry(null, pen, geometry);
    }

    /// <summary>[Query] One sample mapped into the padded scope; NaN becomes the baseline.</summary>
    internal static Point SamplePoint(int index, int count, double value, double width, double height, double pad)
    {
        double x = count <= 1 ? pad : pad + (width - 2 * pad) * index / (count - 1);
        double normalized = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
        double y = (height - pad) - normalized * (height - 2 * pad);
        return new Point(x, y);
    }

    /// <summary>[Query] All samples as points; an empty list stays empty.</summary>
    internal static IReadOnlyList<Point> BuildPoints(IReadOnlyList<float> samples, double width, double height, double pad)
    {
        if (samples.Count == 0)
            return Array.Empty<Point>();

        Point[] points = new Point[samples.Count];
        for (int i = 0; i < points.Length; i++)
            points[i] = SamplePoint(i, points.Length, samples[i], width, height, pad);
        return points;
    }
}
