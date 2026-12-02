using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Renders an adaptive monochrome grid in screen space so the node canvas pans and zooms smoothly like a
/// TouchDesigner network editor without large background surfaces or scrollbars.
/// </summary>
public sealed class CanvasGridLayer : Avalonia.Controls.Control
{
    private const double BaseCellSize = 28.0;
    private const int MajorEvery = 4;

    private static readonly IPen MinorPen = new Pen(new SolidColorBrush(Color.Parse("#111111")), 1.0);
    private static readonly IPen MajorPen = new Pen(new SolidColorBrush(Color.Parse("#1B1B1B")), 1.0);

    public static readonly StyledProperty<double> PanXProperty =
        AvaloniaProperty.Register<CanvasGridLayer, double>(nameof(PanX));

    public static readonly StyledProperty<double> PanYProperty =
        AvaloniaProperty.Register<CanvasGridLayer, double>(nameof(PanY));

    public static readonly StyledProperty<double> ZoomProperty =
        AvaloniaProperty.Register<CanvasGridLayer, double>(nameof(Zoom), 1.0);

    static CanvasGridLayer() => AffectsRender<CanvasGridLayer>(PanXProperty, PanYProperty, ZoomProperty);

    public double PanX
    {
        get => GetValue(PanXProperty);
        set => SetValue(PanXProperty, value);
    }

    public double PanY
    {
        get => GetValue(PanYProperty);
        set => SetValue(PanYProperty, value);
    }

    public double Zoom
    {
        get => GetValue(ZoomProperty);
        set => SetValue(ZoomProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        double width = Bounds.Width;
        double height = Bounds.Height;
        if (width <= 0 || height <= 0 || Zoom <= 0.05)
            return;

        double sceneStep = BaseCellSize;
        while (sceneStep * Zoom < 14.0)
            sceneStep *= 2.0;

        double step = sceneStep * Zoom;
        double startCol = Math.Floor((-PanX) / step);
        double endCol = Math.Ceiling((width - PanX) / step);
        double startRow = Math.Floor((-PanY) / step);
        double endRow = Math.Ceiling((height - PanY) / step);

        for (double col = startCol; col <= endCol; col += 1.0)
        {
            double x = PanX + col * step;
            bool major = ((long)Math.Round(col) % MajorEvery) == 0;
            context.DrawLine(major ? MajorPen : MinorPen, new Point(x, 0), new Point(x, height));
        }

        for (double row = startRow; row <= endRow; row += 1.0)
        {
            double y = PanY + row * step;
            bool major = ((long)Math.Round(row) % MajorEvery) == 0;
            context.DrawLine(major ? MajorPen : MinorPen, new Point(0, y), new Point(width, y));
        }
    }
}
