using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Draws cubic Bezier scene cables with arrowheads plus hover, selection, and live drag-wiring highlights.
/// </summary>
public sealed class EdgeLayer : Avalonia.Controls.Control
{
    private static readonly IPen EdgePen = new Pen(new SolidColorBrush(Color.Parse("#686868")), 1.25);
    private static readonly IPen HoveredPen = new Pen(new SolidColorBrush(Color.Parse("#B8C8D8")), 2.0);
    private static readonly IPen SelectedPen = new Pen(new SolidColorBrush(Color.Parse("#E8E8E8")), 2.25);
    private static readonly IPen PendingPen = new Pen(new SolidColorBrush(Color.Parse("#E8E8E8")), 1.5);
    private static readonly IPen PendingInvalidPen = new Pen(new SolidColorBrush(Color.Parse("#D05A5A")), 1.75);

    private const double ArrowArm = 4.5;

    public static readonly StyledProperty<IReadOnlyList<EdgeViewModel>?> EdgesProperty =
        AvaloniaProperty.Register<EdgeLayer, IReadOnlyList<EdgeViewModel>?>(nameof(Edges));

    public static readonly StyledProperty<EdgeViewModel?> SelectedEdgeProperty =
        AvaloniaProperty.Register<EdgeLayer, EdgeViewModel?>(nameof(SelectedEdge));

    public static readonly StyledProperty<EdgeViewModel?> HoveredEdgeProperty =
        AvaloniaProperty.Register<EdgeLayer, EdgeViewModel?>(nameof(HoveredEdge));

    public static readonly StyledProperty<EdgeViewModel?> PendingEdgeProperty =
        AvaloniaProperty.Register<EdgeLayer, EdgeViewModel?>(nameof(PendingEdge));

    public static readonly StyledProperty<bool> PendingInvalidProperty =
        AvaloniaProperty.Register<EdgeLayer, bool>(nameof(PendingInvalid));

    static EdgeLayer() => AffectsRender<EdgeLayer>(
        EdgesProperty, SelectedEdgeProperty, HoveredEdgeProperty, PendingEdgeProperty, PendingInvalidProperty);

    public IReadOnlyList<EdgeViewModel>? Edges
    {
        get => GetValue(EdgesProperty);
        set => SetValue(EdgesProperty, value);
    }

    public EdgeViewModel? SelectedEdge
    {
        get => GetValue(SelectedEdgeProperty);
        set => SetValue(SelectedEdgeProperty, value);
    }

    public EdgeViewModel? HoveredEdge
    {
        get => GetValue(HoveredEdgeProperty);
        set => SetValue(HoveredEdgeProperty, value);
    }

    public EdgeViewModel? PendingEdge
    {
        get => GetValue(PendingEdgeProperty);
        set => SetValue(PendingEdgeProperty, value);
    }

    public bool PendingInvalid
    {
        get => GetValue(PendingInvalidProperty);
        set => SetValue(PendingInvalidProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        IReadOnlyList<EdgeViewModel>? edges = Edges;
        EdgeViewModel? selected = SelectedEdge;
        EdgeViewModel? hovered = HoveredEdge;

        if (edges is not null)
        {
            for (int i = 0; i < edges.Count; i++)
            {
                EdgeViewModel edge = edges[i];
                IPen pen = edge.SameConnection(selected)
                    ? SelectedPen
                    : edge.SameConnection(hovered) ? HoveredPen : EdgePen;
                DrawCable(context, edge, pen, arrow: true);
            }
        }

        if (PendingEdge is { } pending)
            DrawCable(context, pending, PendingInvalid ? PendingInvalidPen : PendingPen, arrow: false);
    }

    private static void DrawCable(DrawingContext context, EdgeViewModel edge, IPen pen, bool arrow)
    {
        Point tail = new(edge.X1, edge.Y1);
        Point head = new(edge.X2, edge.Y2);
        double offset = edge.ControlOffsetY;

        StreamGeometry geometry = new();
        using (StreamGeometryContext g = geometry.Open())
        {
            g.BeginFigure(tail, isFilled: false);
            g.CubicBezierTo(new Point(tail.X, tail.Y + offset), new Point(head.X, head.Y - offset), head);
            g.EndFigure(isClosed: false);
        }

        context.DrawGeometry(null, pen, geometry);
        if (!arrow)
            return;

        context.DrawLine(pen, new Point(head.X - ArrowArm, head.Y - ArrowArm), head);
        context.DrawLine(pen, new Point(head.X + ArrowArm, head.Y - ArrowArm), head);
    }
}
