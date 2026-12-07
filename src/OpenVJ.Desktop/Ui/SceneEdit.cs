using OpenVJ.Core.Scene;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Pure scene surgery for the canvas: every gesture (wire, cut, palette drop, delete, drag) takes a graph and
/// returns the next one. Arguments are never mutated, and each result is built through
/// <see cref="SceneGraph.Create"/>, so an edit that the engine would reject is rejected here, by the same
/// validator, instead of reaching the frame loop.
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
            return SceneGraph.Create(nodes, graph.Edges, graph.ControlEdges); // no output yet: the card joins the canvas unwired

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
        return SceneGraph.Create(nodes, edges, graph.ControlEdges);
    }

    /// <summary>[Command] Returns a graph with <paramref name="node"/> appended and nothing rewired.</summary>
    public static SceneGraph AppendNode(SceneGraph graph, SceneNode node)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(node);

        List<SceneNode> nodes = new(graph.Nodes.Count + 1);
        nodes.AddRange(graph.Nodes);
        nodes.Add(node);
        return SceneGraph.Create(nodes, graph.Edges, graph.ControlEdges);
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

    /// <summary>
    /// [Command] Wires <paramref name="fromId"/> into <paramref name="toPort"/> of <paramref name="toId"/>,
    /// replacing whatever cable that port carried: one stream per port, so a drop on an occupied port rewires it
    /// instead of growing a second cable. The same instance comes back when that exact cable is already drawn.
    /// A drop that would close a cycle throws <see cref="SceneValidationException"/> from the builder, so the
    /// canvas keeps painting the scene it had instead of a half-wired one.
    /// </summary>
    public static SceneGraph Connect(SceneGraph graph, string fromId, string toId, int toPort)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentException.ThrowIfNullOrEmpty(fromId);
        ArgumentException.ThrowIfNullOrEmpty(toId);

        int occupied = IndexOfCableOnPort(graph, toId, toPort);
        if (occupied >= 0 && string.Equals(graph.Edges[occupied].FromInstanceId, fromId, StringComparison.Ordinal))
            return graph; // the canvas asked for the cable it already draws

        SceneEdge cable = new(fromId, toId, toPort);
        SceneEdge[] edges = new SceneEdge[occupied >= 0 ? graph.Edges.Count : graph.Edges.Count + 1];
        for (int i = 0; i < graph.Edges.Count; i++)
            edges[i] = graph.Edges[i];

        // In place when a cable was replaced, so the untouched cables keep their draw order.
        if (occupied >= 0)
            edges[occupied] = cable;
        else
            edges[graph.Edges.Count] = cable;

        return SceneGraph.Create(graph.Nodes, edges, graph.ControlEdges);
    }

    /// <summary>
    /// [Command] Cuts exactly that cable and leaves every other cable on the same port alone. The same instance
    /// comes back when the cable is not there, so cutting a cable that has already gone is a no-op.
    /// </summary>
    public static SceneGraph Disconnect(SceneGraph graph, string fromId, string toId, int toPort)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentException.ThrowIfNullOrEmpty(fromId);
        ArgumentException.ThrowIfNullOrEmpty(toId);

        int cut = IndexOfCable(graph, fromId, toId, toPort);
        if (cut < 0)
            return graph;

        SceneEdge[] edges = new SceneEdge[graph.Edges.Count - 1];
        for (int i = 0; i < cut; i++)
            edges[i] = graph.Edges[i];
        for (int i = cut + 1; i < graph.Edges.Count; i++)
            edges[i - 1] = graph.Edges[i];

        return SceneGraph.Create(graph.Nodes, edges, graph.ControlEdges);
    }

    /// <summary>
    /// [Command] The palette drop on a cable: cuts <paramref name="fromId"/> -> <paramref name="toId"/> and puts
    /// <paramref name="node"/> in its place, the producer feeding port 0 of the new node and the new node feeding
    /// the consumer's original port. When that cable is not drawn the node still lands on the port between the
    /// two endpoints — an unwired merge input is a legal scene, a silently skipped drop is not.
    /// </summary>
    public static SceneGraph InsertOnEdge(SceneGraph graph, string fromId, string toId, int toPort, SceneNode node)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentException.ThrowIfNullOrEmpty(fromId);
        ArgumentException.ThrowIfNullOrEmpty(toId);
        ArgumentNullException.ThrowIfNull(node);

        List<SceneNode> nodes = new(graph.Nodes.Count + 1);
        nodes.AddRange(graph.Nodes);
        nodes.Add(node);

        int cut = IndexOfCable(graph, fromId, toId, toPort);
        List<SceneEdge> edges = new(graph.Edges.Count + 2);
        for (int i = 0; i < graph.Edges.Count; i++)
        {
            if (i != cut)
                edges.Add(graph.Edges[i]);
        }

        // The producer cable takes the cut cable's slot, the consumer cable goes last: draw order stays stable.
        edges.Insert(cut < 0 ? edges.Count : cut, new SceneEdge(fromId, node.InstanceId, 0));
        edges.Add(new SceneEdge(node.InstanceId, toId, toPort));

        return SceneGraph.Create(nodes, edges, graph.ControlEdges);
    }

    /// <summary>
    /// [Command] Splits a <see cref="ControlEdge"/> across <paramref name="reroute"/>: upstream feeds the reroute
    /// with unity pass-through while downstream preserves all modulation range/curve/invert settings.
    /// </summary>
    public static SceneGraph InsertRerouteOnControlEdge(SceneGraph graph, ControlEdge edge, SceneNode reroute)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(edge);
        ArgumentNullException.ThrowIfNull(reroute);
        if (reroute.Kind != NodeKind.Reroute)
            throw new ArgumentException("Node must have NodeKind.Reroute.", nameof(reroute));

        List<SceneNode> nodes = new(graph.Nodes.Count + 1);
        nodes.AddRange(graph.Nodes);
        nodes.Add(reroute);

        int cut = -1;
        for (int i = 0; i < graph.ControlEdges.Count; i++)
        {
            ControlEdge candidate = graph.ControlEdges[i];
            if (candidate.TargetComponent == edge.TargetComponent
                && string.Equals(candidate.FromInstanceId, edge.FromInstanceId, StringComparison.Ordinal)
                && string.Equals(candidate.FromPortId, edge.FromPortId, StringComparison.Ordinal)
                && string.Equals(candidate.ToInstanceId, edge.ToInstanceId, StringComparison.Ordinal)
                && string.Equals(candidate.ToTargetId, edge.ToTargetId, StringComparison.Ordinal))
            {
                cut = i;
                break;
            }
        }

        List<ControlEdge> controlEdges = new(graph.ControlEdges.Count + 2);
        for (int i = 0; i < graph.ControlEdges.Count; i++)
        {
            if (i != cut)
                controlEdges.Add(graph.ControlEdges[i]);
        }

        ControlEdge upstream = ControlEdge.ForPort(
            edge.FromInstanceId, edge.FromPortId, reroute.InstanceId, SceneGraph.RerouteInputPortId);
        ControlEdge downstream = edge with
        {
            FromInstanceId = reroute.InstanceId,
            FromPortId = SceneGraph.RerouteOutputPortId,
        };

        controlEdges.Insert(cut < 0 ? controlEdges.Count : cut, upstream);
        controlEdges.Add(downstream);
        return SceneGraph.Create(nodes, graph.Edges, controlEdges);
    }

    /// <summary>
    /// [Command] Removes a <see cref="NodeKind.Reroute"/> node and bridges its single incoming video or control cable
    /// directly to all outgoing consumers so deleting a waypoint keeps the live chain connected.
    /// </summary>
    public static SceneGraph RemoveRerouteReconnecting(SceneGraph graph, string rerouteId)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentException.ThrowIfNullOrEmpty(rerouteId);

        int idx = IndexOfNode(graph, rerouteId);
        if (idx < 0)
            return graph;
        if (graph.Nodes[idx].Kind != NodeKind.Reroute)
            return RemoveNode(graph, rerouteId);

        string? incomingVideoFrom = null;
        for (int i = 0; i < graph.Edges.Count; i++)
        {
            if (string.Equals(graph.Edges[i].ToInstanceId, rerouteId, StringComparison.Ordinal))
            {
                incomingVideoFrom = graph.Edges[i].FromInstanceId;
                break;
            }
        }

        ControlEdge? incomingControl = null;
        if (incomingVideoFrom is null)
        {
            for (int i = 0; i < graph.ControlEdges.Count; i++)
            {
                if (string.Equals(graph.ControlEdges[i].ToInstanceId, rerouteId, StringComparison.Ordinal))
                {
                    incomingControl = graph.ControlEdges[i];
                    break;
                }
            }
        }

        if (incomingVideoFrom is null && incomingControl is null)
            return RemoveNode(graph, rerouteId);

        List<SceneNode> nodes = new(graph.Nodes.Count - 1);
        for (int i = 0; i < graph.Nodes.Count; i++)
        {
            if (i != idx)
                nodes.Add(graph.Nodes[i]);
        }

        List<SceneEdge> edges = new(graph.Edges.Count);
        for (int i = 0; i < graph.Edges.Count; i++)
        {
            SceneEdge e = graph.Edges[i];
            if (string.Equals(e.ToInstanceId, rerouteId, StringComparison.Ordinal))
                continue;
            if (string.Equals(e.FromInstanceId, rerouteId, StringComparison.Ordinal))
            {
                if (incomingVideoFrom is not null)
                    edges.Add(e with { FromInstanceId = incomingVideoFrom });
                continue;
            }
            edges.Add(e);
        }

        List<ControlEdge> controlEdges = new(graph.ControlEdges.Count);
        for (int i = 0; i < graph.ControlEdges.Count; i++)
        {
            ControlEdge c = graph.ControlEdges[i];
            if (string.Equals(c.ToInstanceId, rerouteId, StringComparison.Ordinal))
                continue;
            if (string.Equals(c.FromInstanceId, rerouteId, StringComparison.Ordinal))
            {
                if (incomingControl is not null)
                {
                    controlEdges.Add(c with
                    {
                        FromInstanceId = incomingControl.FromInstanceId,
                        FromPortId = incomingControl.FromPortId,
                        Bypass = c.Bypass || incomingControl.Bypass,
                    });
                }
                continue;
            }
            controlEdges.Add(c);
        }

        return SceneGraph.Create(nodes, edges, controlEdges);
    }

    /// <summary>
    /// [Command] Drops one card and every video/control cable that touched it. Removing the only output node is allowed here:
    /// the editor edits, and the compiler is what refuses a scene with nothing left to present.
    /// </summary>
    public static SceneGraph RemoveNode(SceneGraph graph, string instanceId)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentException.ThrowIfNullOrEmpty(instanceId);

        int removed = IndexOfNode(graph, instanceId);
        if (removed < 0)
            return graph;

        List<SceneNode> nodes = new(graph.Nodes.Count - 1);
        for (int i = 0; i < graph.Nodes.Count; i++)
        {
            if (i != removed)
                nodes.Add(graph.Nodes[i]);
        }

        List<SceneEdge> edges = new(graph.Edges.Count);
        for (int i = 0; i < graph.Edges.Count; i++)
        {
            SceneEdge edge = graph.Edges[i];
            if (string.Equals(edge.FromInstanceId, instanceId, StringComparison.Ordinal))
                continue; // the card produced this stream
            if (string.Equals(edge.ToInstanceId, instanceId, StringComparison.Ordinal))
                continue; // the card consumed it

            edges.Add(edge);
        }

        List<ControlEdge> controlEdges = new(graph.ControlEdges.Count);
        for (int i = 0; i < graph.ControlEdges.Count; i++)
        {
            ControlEdge edge = graph.ControlEdges[i];
            if (string.Equals(edge.FromInstanceId, instanceId, StringComparison.Ordinal)
                || string.Equals(edge.ToInstanceId, instanceId, StringComparison.Ordinal))
            {
                continue;
            }
            controlEdges.Add(edge);
        }

        return SceneGraph.Create(nodes, edges, controlEdges);
    }

    /// <summary>
    /// [Command] Pins where the shell draws one card; rank layout only fills in the nodes nobody has dragged.
    /// The canvas is unbounded — negative coordinates are real space to the left/above — so any finite pin is
    /// kept, and the same instance comes back when the pin did not move.
    /// </summary>
    public static SceneGraph MoveNode(SceneGraph graph, string instanceId, double x, double y)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        if (!double.IsFinite(x) || !double.IsFinite(y))
            return graph;

        int moved = IndexOfNode(graph, instanceId);
        if (moved < 0)
            return graph;

        SceneNode node = graph.Nodes[moved];
        CanvasPosition pinned = new((float)x, (float)y);
        if (node.Position == pinned)
            return graph;

        SceneNode[] nodes = new SceneNode[graph.Nodes.Count];
        for (int i = 0; i < nodes.Length; i++)
            nodes[i] = graph.Nodes[i];
        nodes[moved] = node with { Position = pinned };

        return SceneGraph.Create(nodes, graph.Edges, graph.ControlEdges);
    }

    /// <summary>
    /// [Command] Pins or unpins <paramref name="paramId"/> in <see cref="SceneNode.ExposedParams"/> on
    /// <paramref name="instanceId"/> so the parameter shows as a direct modulation socket on the node card.
    /// </summary>
    public static SceneGraph SetParamExposed(SceneGraph graph, string instanceId, string paramId, bool exposed)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        ArgumentException.ThrowIfNullOrEmpty(paramId);

        int idx = IndexOfNode(graph, instanceId);
        if (idx < 0)
            return graph;

        SceneNode node = graph.Nodes[idx];
        IReadOnlyList<string> current = node.ExposedParams ?? SceneNode.EmptyExposedParams;
        bool already = false;
        for (int i = 0; i < current.Count; i++)
        {
            if (string.Equals(current[i], paramId, StringComparison.Ordinal))
            {
                already = true;
                break;
            }
        }

        if (already == exposed)
            return graph;

        List<string> next = new(current.Count + (exposed ? 1 : 0));
        for (int i = 0; i < current.Count; i++)
        {
            if (exposed || !string.Equals(current[i], paramId, StringComparison.Ordinal))
                next.Add(current[i]);
        }
        if (exposed)
            next.Add(paramId);

        SceneNode[] nodes = new SceneNode[graph.Nodes.Count];
        for (int i = 0; i < nodes.Length; i++)
            nodes[i] = i == idx ? node with { ExposedParams = next } : graph.Nodes[i];

        return SceneGraph.Create(nodes, graph.Edges, graph.ControlEdges);
    }

    /// <summary>
    /// [Command] Wires a control edge. If targeting a control node's signal input port, any existing edge on that
    /// input port is replaced; if targeting a parameter, exact-matching source/target/component replaces in place.
    /// </summary>
    public static SceneGraph ConnectControl(SceneGraph graph, ControlEdge edge)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(edge);

        bool targetIsSignalInput = false;
        for (int i = 0; i < graph.Nodes.Count; i++)
        {
            SceneNode node = graph.Nodes[i];
            if (string.Equals(node.InstanceId, edge.ToInstanceId, StringComparison.Ordinal)
                && node.Kind.IsControl()
                && ControlNodeCatalog.TryGet(node.EffectId, out ControlNodeDescriptor? desc)
                && desc.FindInput(edge.ToTargetId) is not null)
            {
                targetIsSignalInput = true;
                break;
            }
        }

        List<ControlEdge> next = new(graph.ControlEdges.Count + 1);
        bool replaced = false;
        for (int i = 0; i < graph.ControlEdges.Count; i++)
        {
            ControlEdge existing = graph.ControlEdges[i];
            bool matchPort = targetIsSignalInput
                && string.Equals(existing.ToInstanceId, edge.ToInstanceId, StringComparison.Ordinal)
                && string.Equals(existing.ToTargetId, edge.ToTargetId, StringComparison.Ordinal);
            bool matchExact = !targetIsSignalInput
                && string.Equals(existing.FromInstanceId, edge.FromInstanceId, StringComparison.Ordinal)
                && string.Equals(existing.FromPortId, edge.FromPortId, StringComparison.Ordinal)
                && string.Equals(existing.ToInstanceId, edge.ToInstanceId, StringComparison.Ordinal)
                && string.Equals(existing.ToTargetId, edge.ToTargetId, StringComparison.Ordinal)
                && existing.TargetComponent == edge.TargetComponent;

            if (matchPort || matchExact)
            {
                if (!replaced)
                {
                    next.Add(edge);
                    replaced = true;
                }
                continue;
            }

            next.Add(existing);
        }

        if (!replaced)
            next.Add(edge);

        return SceneGraph.Create(graph.Nodes, graph.Edges, next);
    }

    /// <summary>[Command] Removes one matching control edge from <paramref name="graph"/>.</summary>
    public static SceneGraph DisconnectControl(SceneGraph graph, string fromId, string fromPortId,
        string toId, string toTargetId, int component)
    {
        ArgumentNullException.ThrowIfNull(graph);

        int cut = -1;
        for (int i = 0; i < graph.ControlEdges.Count; i++)
        {
            ControlEdge e = graph.ControlEdges[i];
            if (e.TargetComponent == component
                && string.Equals(e.FromInstanceId, fromId, StringComparison.Ordinal)
                && string.Equals(e.FromPortId, fromPortId, StringComparison.Ordinal)
                && string.Equals(e.ToInstanceId, toId, StringComparison.Ordinal)
                && string.Equals(e.ToTargetId, toTargetId, StringComparison.Ordinal))
            {
                cut = i;
                break;
            }
        }

        if (cut < 0)
            return graph;

        ControlEdge[] next = new ControlEdge[graph.ControlEdges.Count - 1];
        for (int i = 0; i < cut; i++)
            next[i] = graph.ControlEdges[i];
        for (int i = cut + 1; i < graph.ControlEdges.Count; i++)
            next[i - 1] = graph.ControlEdges[i];

        return SceneGraph.Create(graph.Nodes, graph.Edges, next);
    }

    /// <summary>[Query] True when a control edge from <paramref name="fromId"/> into <paramref name="toId"/> would close a loop.</summary>
    public static bool WouldControlCycle(SceneGraph graph, string fromId, string toId)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (string.IsNullOrEmpty(fromId) || string.IsNullOrEmpty(toId))
            return false;

        Dictionary<string, int> indexById = new(graph.Nodes.Count, StringComparer.Ordinal);
        for (int i = 0; i < graph.Nodes.Count; i++)
            indexById[graph.Nodes[i].InstanceId] = i;

        if (!indexById.TryGetValue(fromId, out int from) || !indexById.TryGetValue(toId, out int to))
            return false;
        if (from == to)
            return true;

        List<int>?[] outgoing = new List<int>?[graph.Nodes.Count];
        for (int i = 0; i < graph.ControlEdges.Count; i++)
        {
            int producer = indexById[graph.ControlEdges[i].FromInstanceId];
            (outgoing[producer] ??= new List<int>(1)).Add(indexById[graph.ControlEdges[i].ToInstanceId]);
        }

        bool[] seen = new bool[graph.Nodes.Count];
        Stack<int> pending = new();
        seen[to] = true;
        pending.Push(to);
        while (pending.Count > 0)
        {
            List<int>? consumers = outgoing[pending.Pop()];
            if (consumers is null)
                continue;

            for (int i = 0; i < consumers.Count; i++)
            {
                int next = consumers[i];
                if (next == from)
                    return true;
                if (!seen[next])
                {
                    seen[next] = true;
                    pending.Push(next);
                }
            }
        }

        return false;
    }

    /// <summary>
    /// [Query] True when a cable from <paramref name="fromId"/> into <paramref name="toId"/> would close a loop:
    /// the canvas paints the dragged cable red before the drop lands. Walks forward from the consumer, and an
    /// id the scene does not have answers false, so a drag over a node that just vanished cannot throw mid-paint.
    /// </summary>
    public static bool WouldCycle(SceneGraph graph, string fromId, string toId)
    {
        ArgumentNullException.ThrowIfNull(graph);

        if (string.IsNullOrEmpty(fromId) || string.IsNullOrEmpty(toId))
            return false;

        Dictionary<string, int> indexById = new(graph.Nodes.Count, StringComparer.Ordinal);
        for (int i = 0; i < graph.Nodes.Count; i++)
            indexById[graph.Nodes[i].InstanceId] = i;

        if (!indexById.TryGetValue(fromId, out int from) || !indexById.TryGetValue(toId, out int to))
            return false;
        if (from == to)
            return true; // a node feeding itself is the shortest loop there is

        List<int>?[] outgoing = new List<int>?[graph.Nodes.Count];
        for (int i = 0; i < graph.Edges.Count; i++)
        {
            int producer = indexById[graph.Edges[i].FromInstanceId];
            (outgoing[producer] ??= new List<int>(1)).Add(indexById[graph.Edges[i].ToInstanceId]);
        }

        // Iterative rather than recursive: a long chain of effects must not overflow the stack on a pointer move.
        bool[] seen = new bool[graph.Nodes.Count];
        Stack<int> pending = new();
        seen[to] = true;
        pending.Push(to);
        while (pending.Count > 0)
        {
            List<int>? consumers = outgoing[pending.Pop()];
            if (consumers is null)
                continue; // a sink: nothing downstream of an output but the presenters

            for (int i = 0; i < consumers.Count; i++)
            {
                int candidate = consumers[i];
                if (candidate == from)
                    return true;
                if (seen[candidate])
                    continue;

                seen[candidate] = true;
                pending.Push(candidate);
            }
        }

        return false;
    }

    /// <summary>[Query] Index of one node by instance id, -1 when the scene has no such card.</summary>
    private static int IndexOfNode(SceneGraph graph, string instanceId)
    {
        for (int i = 0; i < graph.Nodes.Count; i++)
        {
            if (string.Equals(graph.Nodes[i].InstanceId, instanceId, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    /// <summary>[Query] Index of the cable into <paramref name="toPort"/> of <paramref name="toId"/>, -1 when free.</summary>
    private static int IndexOfCableOnPort(SceneGraph graph, string toId, int toPort)
    {
        for (int i = 0; i < graph.Edges.Count; i++)
        {
            SceneEdge edge = graph.Edges[i];
            if (edge.ToPort == toPort && string.Equals(edge.ToInstanceId, toId, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    /// <summary>[Query] Index of that exact cable, -1 when it is not drawn (a stale drop, a second cut).</summary>
    private static int IndexOfCable(SceneGraph graph, string fromId, string toId, int toPort)
    {
        for (int i = 0; i < graph.Edges.Count; i++)
        {
            SceneEdge edge = graph.Edges[i];
            if (edge.ToPort != toPort)
                continue;
            if (!string.Equals(edge.ToInstanceId, toId, StringComparison.Ordinal))
                continue;
            if (string.Equals(edge.FromInstanceId, fromId, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }
}
