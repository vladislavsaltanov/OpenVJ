using OpenVJ.Core.Scene;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Pure scene surgery for the canvas. One insertion point today: an effect between whatever feeds the output and
/// the output itself. The new graph is built through <see cref="SceneGraph.Create"/>, so an edit that the engine
/// would reject is rejected here, by the same validator, instead of reaching the frame loop.
/// </summary>
public static class SceneEdit
{
    /// <summary>[Command] Returns a graph with <paramref name="node"/> wired in front of the first output node.</summary>
    public static SceneGraph InsertBeforeOutput(SceneGraph graph, SceneNode node)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(node);

        List<SceneNode> nodes = new(graph.Nodes.Count + 1);
        nodes.AddRange(graph.Nodes);
        nodes.Add(node);

        int output = IndexOfOutput(graph);
        if (output < 0)
            return SceneGraph.Create(nodes, graph.Edges); // no output yet: the card joins the canvas unwired

        string outputId = graph.Nodes[output].InstanceId;
        List<SceneEdge> edges = new(graph.Edges.Count + 1);
        string? producerId = null;
        for (int i = 0; i < graph.Edges.Count; i++)
        {
            SceneEdge edge = graph.Edges[i];
            if (edge.ToPort == 0 && string.Equals(edge.ToInstanceId, outputId, StringComparison.Ordinal))
            {
                producerId = edge.FromInstanceId; // the new node takes this cable's place
                continue;
            }

            edges.Add(edge);
        }

        if (producerId is not null)
            edges.Add(new SceneEdge(producerId, node.InstanceId, 0));

        edges.Add(new SceneEdge(node.InstanceId, outputId, 0));
        return SceneGraph.Create(nodes, edges);
    }

    /// <summary>[Query] Index of the presented output node, -1 when the scene has none.</summary>
    public static int IndexOfOutput(SceneGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);

        for (int i = 0; i < graph.Nodes.Count; i++)
        {
            if (graph.Nodes[i].Kind == NodeKind.Output)
                return i;
        }

        return -1;
    }
}
