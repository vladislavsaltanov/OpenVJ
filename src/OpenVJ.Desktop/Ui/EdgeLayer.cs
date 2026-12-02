using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using OpenVJ.Core.Scene;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Draws cubic Bezier scene cables: solid monochrome vertical video cables and dashed cyan/amber horizontal
/// control cables, with hover, selection, and live drag-wiring highlights.
/// </summary>
public sealed class EdgeLayer : Avalonia.Controls.Control
{
    private static readonly IPen EdgePen = new Pen(new SolidColorBrush(Color.Parse("#686868")), 1.25);
    private static readonly IPen HoveredPen = new Pen(new SolidColorBrush(Color.Parse("#B8C8D8")), 2.0);
    private static readonly IPen SelectedPen = new Pen(new SolidColorBrush(Color.Parse("#E8E8E8")), 2.25);
    private static readonly IPen PendingPen = new Pen(new SolidColorBrush(Color.Parse("#E8E8E8")), 1.5);
    private static readonly IPen PendingInvalidPen = new Pen(new SolidColorBrush(Color.Parse("#D05A5A")), 1.75);

    private static readonly DashStyle ControlDash = new([4.0, 3.0], 0.0);
    private static readonly IPen ControlScalarPen = new Pen(new SolidColorBrush(Color.Parse("#4FD1C5")), 1.35, ControlDash);
    private static readonly IPen ControlSpectrumPen = new Pen(new SolidColorBrush(Color.Parse("#E2B74F")), 1.35, ControlDash);
    private static readonly IPen ControlDimmedPen = new Pen(new SolidColorBrush(Color.Parse("#554FD1C5")), 1.0, ControlDash);
    private static readonly IPen ControlSpectrumDimmedPen = new Pen(new SolidColorBrush(Color.Parse("#55E2B74F")), 1.0, ControlDash);
    private static readonly IPen ControlBypassedPen = new Pen(new SolidColorBrush(Color.Parse("#4A5656")), 1.0, ControlDash);
    private static readonly IPen ControlHoveredPen = new Pen(new SolidColorBrush(Color.Parse("#8EF2E8")), 2.1, ControlDash);
    private static readonly IPen ControlSpectrumHoveredPen = new Pen(new SolidColorBrush(Color.Parse("#F6D46B")), 2.1, ControlDash);
    private static readonly IPen ControlSelectedPen = new Pen(new SolidColorBrush(Color.Parse("#F5E88E")), 2.25, ControlDash);
    private static readonly IPen ControlPendingPen = new Pen(new SolidColorBrush(Color.Parse("#7DE8DC")), 1.6, ControlDash);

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

    public static readonly StyledProperty<string?> ActiveNodeIdProperty =
        AvaloniaProperty.Register<EdgeLayer, string?>(nameof(ActiveNodeId));

    static EdgeLayer() => AffectsRender<EdgeLayer>(
        EdgesProperty, SelectedEdgeProperty, HoveredEdgeProperty, PendingEdgeProperty, PendingInvalidProperty, ActiveNodeIdProperty);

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

    public string? ActiveNodeId
    {
        get => GetValue(ActiveNodeIdProperty);
        set => SetValue(ActiveNodeIdProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        IReadOnlyList<EdgeViewModel>? edges = Edges;
        EdgeViewModel? selected = SelectedEdge;
        EdgeViewModel? hovered = HoveredEdge;
        string? activeNodeId = ActiveNodeId;

        if (edges is not null)
        {
            for (int i = 0; i < edges.Count; i++)
            {
                EdgeViewModel edge = edges[i];
                IPen pen = SelectPen(edge, selected, hovered, activeNodeId);
                DrawCable(context, edge, pen, arrow: true);
            }
        }

        if (PendingEdge is { } pending)
        {
            IPen pendingPen = PendingInvalid
                ? PendingInvalidPen
                : (pending.IsControl ? ControlPendingPen : PendingPen);
            DrawCable(context, pending, pendingPen, arrow: false);
        }
    }

    private static IPen SelectPen(EdgeViewModel edge, EdgeViewModel? selected, EdgeViewModel? hovered, string? activeNodeId)
    {
        bool hasActiveNode = !string.IsNullOrEmpty(activeNodeId);
        bool touchesActive = hasActiveNode
            && (string.Equals(edge.FromId, activeNodeId, StringComparison.Ordinal)
                || string.Equals(edge.ToId, activeNodeId, StringComparison.Ordinal));

        if (!edge.IsControl)
        {
            return edge.SameConnection(selected)
                ? SelectedPen
                : edge.SameConnection(hovered) || touchesActive ? HoveredPen : EdgePen;
        }

        if (edge.SameConnection(selected))
            return ControlSelectedPen;
        if (edge.SameConnection(hovered) || (touchesActive && !edge.Bypass))
            return edge.SignalKind == PortKind.Spectrum ? ControlSpectrumHoveredPen : ControlHoveredPen;
        if (edge.Bypass)
            return ControlBypassedPen;
        if (hasActiveNode && !touchesActive)
            return edge.SignalKind == PortKind.Spectrum ? ControlSpectrumDimmedPen : ControlDimmedPen;

        return edge.SignalKind == PortKind.Spectrum ? ControlSpectrumPen : ControlScalarPen;
    }

    private static void DrawCable(DrawingContext context, EdgeViewModel edge, IPen pen, bool arrow)
    {
        Point tail = new(edge.X1, edge.Y1);
        Point head = new(edge.X2, edge.Y2);

        StreamGeometry geometry = new();
        using (StreamGeometryContext g = geometry.Open())
        {
            g.BeginFigure(tail, isFilled: false);
            if (edge.IsControl)
            {
                double dx = edge.ControlOffsetX;
                g.CubicBezierTo(new Point(tail.X + dx, tail.Y), new Point(head.X - dx, head.Y), head);
            }
            else
            {
                double dy = edge.ControlOffsetY;
                g.CubicBezierTo(new Point(tail.X, tail.Y + dy), new Point(head.X, head.Y - dy), head);
            }
            g.EndFigure(isClosed: false);
        }

        context.DrawGeometry(null, pen, geometry);
        if (!arrow)
            return;

        if (edge.IsControl)
        {
            context.DrawLine(pen, new Point(head.X - ArrowArm, head.Y - ArrowArm), head);
            context.DrawLine(pen, new Point(head.X - ArrowArm, head.Y + ArrowArm), head);
            return;
        }

        context.DrawLine(pen, new Point(head.X - ArrowArm, head.Y - ArrowArm), head);
        context.DrawLine(pen, new Point(head.X + ArrowArm, head.Y - ArrowArm), head);
    }
}
