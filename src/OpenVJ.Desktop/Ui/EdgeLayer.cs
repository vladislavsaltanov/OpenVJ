using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Draws the scene cables: one thin line per edge plus a two-stroke arrow head at the consumer, and the cable being
/// dragged from an output dot. The view models keep plain numbers (<see cref="EdgeViewModel"/>), so the geometry
/// maths lives in this control and nowhere else.
/// </summary>
public sealed class EdgeLayer : Avalonia.Controls.Control
{
    private static readonly IPen EdgePen = new Pen(new SolidColorBrush(Color.Parse("#5E5E5E")), 1.0);

    /// <summary>Cable in flight: light while legal, red when the drop would close a cycle (spec §11.2).</summary>
    private static readonly IPen PendingPen = new Pen(new SolidColorBrush(Color.Parse("#E8E8E8")), 1.0);

    private static readonly IPen PendingInvalidPen = new Pen(new SolidColorBrush(Color.Parse("#D05A5A")), 1.0);

    /// <summary>Arm length of the arrow head, in device-independent pixels.</summary>
    private const double ArrowArm = 4.0;

    public static readonly StyledProperty<IReadOnlyList<EdgeViewModel>?> EdgesProperty =
        AvaloniaProperty.Register<EdgeLayer, IReadOnlyList<EdgeViewModel>?>(nameof(Edges));

    public static readonly StyledProperty<EdgeViewModel?> PendingEdgeProperty =
        AvaloniaProperty.Register<EdgeLayer, EdgeViewModel?>(nameof(PendingEdge));

    public static readonly StyledProperty<bool> PendingInvalidProperty =
        AvaloniaProperty.Register<EdgeLayer, bool>(nameof(PendingInvalid));

    static EdgeLayer() => AffectsRender<EdgeLayer>(EdgesProperty, PendingEdgeProperty, PendingInvalidProperty);

    public IReadOnlyList<EdgeViewModel>? Edges
    {
        get => GetValue(EdgesProperty);
        set => SetValue(EdgesProperty, value);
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
        if (edges is not null)
        {
            for (int i = 0; i < edges.Count; i++)
                DrawCable(context, edges[i], EdgePen, arrow: true);
        }

        if (PendingEdge is { } pending)
            DrawCable(context, pending, PendingInvalid ? PendingInvalidPen : PendingPen, arrow: false);
    }

    private static void DrawCable(DrawingContext context, EdgeViewModel edge, IPen pen, bool arrow)
    {
        Point tail = new(edge.X1, edge.Y1);
        Point head = new(edge.X2, edge.Y2);

        context.DrawLine(pen, tail, head);
        if (!arrow)
            return;

        context.DrawLine(pen, new Point(head.X - ArrowArm, head.Y - ArrowArm), head);
        context.DrawLine(pen, new Point(head.X + ArrowArm, head.Y - ArrowArm), head);
    }
}
