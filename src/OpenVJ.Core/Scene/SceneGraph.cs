using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace OpenVJ.Core.Scene;

/// <summary>
/// Validated, deeply immutable scene DAG. Construction is the only entry point, so every graph the compiler or the
/// scheduler sees is already acyclic, port-consistent, free of duplicate ids, and backed by immutable collections
/// (parse, don't validate).
/// </summary>
public sealed class SceneGraph
{
    /// <summary>Maximum number of video input ports on <c>core.merge</c> and multi-input effects.</summary>
    internal const int MaxVideoInputPorts = 4;

    /// <summary><c>core.merge</c> accepts four input ports (spec §7.1: "2..4 входных потока").</summary>
    internal const int MergePortCount = MaxVideoInputPorts;

    /// <summary>Canonical effect id for domain-adaptive <see cref="NodeKind.Reroute"/> nodes.</summary>
    public const string RerouteEffectId = "core.reroute";

    /// <summary>Canonical input port id for control-domain <see cref="NodeKind.Reroute"/> nodes.</summary>
    public const string RerouteInputPortId = "in";

    /// <summary>Canonical output port id for control-domain <see cref="NodeKind.Reroute"/> nodes.</summary>
    public const string RerouteOutputPortId = "out";

    private SceneGraph(
        ImmutableArray<SceneNode> nodes,
        ImmutableArray<SceneEdge> edges,
        ImmutableArray<ControlEdge> controlEdges)
    {
        Nodes = nodes;
        Edges = edges;
        ControlEdges = controlEdges;
    }

    /// <summary>Legal empty scene: a bank slot with nothing wired yet.</summary>
    public static SceneGraph Empty { get; } = new(
        ImmutableArray<SceneNode>.Empty,
        ImmutableArray<SceneEdge>.Empty,
        ImmutableArray<ControlEdge>.Empty);

    public IReadOnlyList<SceneNode> Nodes { get; }

    public IReadOnlyList<SceneEdge> Edges { get; }

    /// <summary>Control-domain cables routing signals/spectrum into control inputs or node parameters.</summary>
    public IReadOnlyList<ControlEdge> ControlEdges { get; }

    /// <summary>
    /// [Query] Upper-bound video input port count per node kind; <see cref="SceneCompiler"/> narrows
    /// <see cref="NodeKind.Effect"/> against each effect's declared <see cref="IEffect.InputPorts"/>.
    /// </summary>
    internal static int PortCountOf(NodeKind kind)
        => kind is NodeKind.Merge or NodeKind.Effect ? MaxVideoInputPorts : 1;

    /// <summary>
    /// [Query] Builds a graph with video edges only; control edges default to empty.
    /// </summary>
    public static SceneGraph Create(IEnumerable<SceneNode> nodes, IEnumerable<SceneEdge> edges)
        => Create(nodes, edges, Array.Empty<ControlEdge>());

    /// <summary>
    /// [Query] Builds a validated video + control graph or throws <see cref="SceneValidationException"/>: unique
    /// instance ids, existing endpoints, domain-compatible ports, one cable per input port, and no cycles.
    /// </summary>
    public static SceneGraph Create(
        IEnumerable<SceneNode> nodes,
        IEnumerable<SceneEdge> edges,
        IEnumerable<ControlEdge>? controlEdges)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(edges);

        SceneNode[] nodeArray = nodes.ToArray();
        SceneEdge[] edgeArray = edges.ToArray();
        ControlEdge[] controlArray = controlEdges is null ? Array.Empty<ControlEdge>() : controlEdges.ToArray();

        Dictionary<string, int> indexById = new(nodeArray.Length, StringComparer.Ordinal);
        for (int i = 0; i < nodeArray.Length; i++)
        {
            SceneNode node = nodeArray[i];
            if (node is null)
                throw new SceneValidationException($"node at index {i} is null");
            if (string.IsNullOrEmpty(node.InstanceId))
                throw new SceneValidationException($"node at index {i} has no instanceId");
            if (!indexById.TryAdd(node.InstanceId, i))
                throw new SceneValidationException($"duplicate instanceId '{node.InstanceId}'");
            nodeArray[i] = node.Freeze();
        }

        List<int>[] outgoing = new List<int>[nodeArray.Length];
        int[] inDegree = new int[nodeArray.Length];
        for (int i = 0; i < outgoing.Length; i++)
            outgoing[i] = new List<int>();

        HashSet<(int Node, int Port)> wiredPorts = new(edgeArray.Length);
        for (int e = 0; e < edgeArray.Length; e++)
        {
            SceneEdge edge = edgeArray[e];
            if (!indexById.TryGetValue(edge.FromInstanceId, out int from))
                throw new SceneValidationException($"edge {e} starts at unknown node '{edge.FromInstanceId}'");
            if (!indexById.TryGetValue(edge.ToInstanceId, out int to))
                throw new SceneValidationException($"edge {e} ends at unknown node '{edge.ToInstanceId}'");

            int ports = PortCountOf(nodeArray[to].Kind);
            if (edge.ToPort < 0 || edge.ToPort >= ports)
                throw new SceneValidationException(
                    $"node '{edge.ToInstanceId}' has {ports} input port(s), so port {edge.ToPort} does not exist");
            if (!wiredPorts.Add((to, edge.ToPort)))
                throw new SceneValidationException(
                    $"port {edge.ToPort} of node '{edge.ToInstanceId}' is already wired");

            outgoing[from].Add(to);
            inDegree[to]++;
        }

        // Kahn: whatever never becomes ready sits on a cycle or behind one. Peeling those nodes keeps the
        // cycle search linear instead of a recursive DFS that a long chain could overflow.
        int[] remaining = (int[])inDegree.Clone();
        Queue<int> ready = new();
        for (int i = 0; i < remaining.Length; i++)
        {
            if (remaining[i] == 0)
                ready.Enqueue(i);
        }

        int visited = 0;
        while (ready.Count > 0)
        {
            int node = ready.Dequeue();
            visited++;
            foreach (int next in outgoing[node])
            {
                if (--remaining[next] == 0)
                    ready.Enqueue(next);
            }
        }

        if (visited != nodeArray.Length)
        {
            IReadOnlyList<string> cycle = FindCycle(nodeArray, outgoing, remaining);
            string path = cycle.Count > 0 ? string.Join(" -> ", cycle) + " -> " + cycle[0] : "unresolved";
            throw new SceneValidationException($"the scene has a cycle: {path}", cycle);
        }

        // Endpoint-kind check runs after cycle detection so cycles closed through Output/Source nodes still report CyclePath.
        bool[] hasIncomingVideo = new bool[nodeArray.Length];
        for (int e = 0; e < edgeArray.Length; e++)
        {
            int from = indexById[edgeArray[e].FromInstanceId];
            int to = indexById[edgeArray[e].ToInstanceId];
            if (nodeArray[from].Kind == NodeKind.Output || nodeArray[from].Kind.IsControl())
                throw new SceneValidationException($"node '{edgeArray[e].FromInstanceId}' cannot produce video edges");
            if (nodeArray[to].Kind == NodeKind.Source || nodeArray[to].Kind.IsControl())
                throw new SceneValidationException($"node '{edgeArray[e].ToInstanceId}' cannot accept video edges");
            hasIncomingVideo[to] = true;
        }

        for (int e = 0; e < edgeArray.Length; e++)
        {
            int from = indexById[edgeArray[e].FromInstanceId];
            if (nodeArray[from].Kind == NodeKind.Reroute && !hasIncomingVideo[from])
                throw new SceneValidationException($"reroute node '{edgeArray[e].FromInstanceId}' has no incoming video edge");
        }

        ValidateControlEdges(nodeArray, indexById, controlArray, hasIncomingVideo);

        return new SceneGraph(
            ImmutableCollectionsMarshal.AsImmutableArray(nodeArray),
            ImmutableCollectionsMarshal.AsImmutableArray(edgeArray),
            ImmutableCollectionsMarshal.AsImmutableArray(controlArray));
    }

    private static void ValidateControlEdges(
        SceneNode[] nodeArray,
        Dictionary<string, int> indexById,
        ControlEdge[] controlArray,
        bool[] hasIncomingVideo)
    {
        if (controlArray.Length == 0)
            return;

        List<int>[] outgoing = new List<int>[nodeArray.Length];
        int[] inDegree = new int[nodeArray.Length];
        for (int i = 0; i < outgoing.Length; i++)
            outgoing[i] = new List<int>();

        int[] incomingRerouteEdge = new int[nodeArray.Length];
        Array.Fill(incomingRerouteEdge, -1);
        HashSet<(int Node, string Port)> wiredSignalPorts = new(controlArray.Length);

        for (int e = 0; e < controlArray.Length; e++)
        {
            ControlEdge edge = controlArray[e];
            if (edge is null)
                throw new SceneValidationException($"control edge {e} is null");
            if (!indexById.TryGetValue(edge.FromInstanceId, out int from))
                throw new SceneValidationException($"control edge {e} starts at unknown node '{edge.FromInstanceId}'");
            if (!indexById.TryGetValue(edge.ToInstanceId, out int to))
                throw new SceneValidationException($"control edge {e} ends at unknown node '{edge.ToInstanceId}'");
            if (string.IsNullOrEmpty(edge.FromPortId))
                throw new SceneValidationException($"control edge {e} has an empty FromPortId");
            if (string.IsNullOrEmpty(edge.ToTargetId))
                throw new SceneValidationException($"control edge {e} has an empty ToTargetId");
            if (edge.TargetComponent is < 0 or > 3)
                throw new SceneValidationException($"control edge {e} TargetComponent {edge.TargetComponent} must be 0..3");
            if (!float.IsFinite(edge.Amount) || !float.IsFinite(edge.Offset)
                || !float.IsFinite(edge.RangeMin) || !float.IsFinite(edge.RangeMax))
                throw new SceneValidationException($"control edge {e} carries a non-finite scaling value");

            SceneNode fromNode = nodeArray[from];
            SceneNode toNode = nodeArray[to];
            if (!fromNode.Kind.IsControl() && !ControlNodeCatalog.IsVideoAudioProducer(fromNode) && fromNode.Kind != NodeKind.Reroute)
                throw new SceneValidationException($"video node '{edge.FromInstanceId}' cannot produce control edges");
            if (toNode.Kind == NodeKind.Source)
                throw new SceneValidationException($"node '{edge.ToInstanceId}' cannot accept control edges");

            if (fromNode.Kind == NodeKind.Reroute)
            {
                if (hasIncomingVideo[from])
                    throw new SceneValidationException($"reroute node '{edge.FromInstanceId}' cannot mix video and control domains");
                if (!string.Equals(edge.FromPortId, RerouteOutputPortId, StringComparison.Ordinal))
                {
                    throw new SceneValidationException(
                        $"reroute node '{edge.FromInstanceId}' has no output port '{edge.FromPortId}'");
                }
            }

            if (toNode.Kind == NodeKind.Reroute)
            {
                if (hasIncomingVideo[to])
                    throw new SceneValidationException($"reroute node '{edge.ToInstanceId}' cannot mix video and control domains");
                if (!string.Equals(edge.ToTargetId, RerouteInputPortId, StringComparison.Ordinal))
                {
                    throw new SceneValidationException(
                        $"reroute node '{edge.ToInstanceId}' only accepts control input '{RerouteInputPortId}'");
                }
                if (incomingRerouteEdge[to] >= 0)
                {
                    throw new SceneValidationException(
                        $"control input '{edge.ToTargetId}' of node '{edge.ToInstanceId}' is already wired");
                }
                incomingRerouteEdge[to] = e;
            }
            else if ((toNode.Kind.IsControl() || toNode.Kind == NodeKind.Output)
                && ControlNodeCatalog.TryGetForNode(toNode, out ControlNodeDescriptor? toDesc)
                && toDesc.FindInput(edge.ToTargetId) is not null)
            {
                // Multiple audio/video streams can mix into an Output node's audio pin; single-slot control ports stay 1:1.
                if (toNode.Kind != NodeKind.Output && !wiredSignalPorts.Add((to, edge.ToTargetId)))
                {
                    throw new SceneValidationException(
                        $"control input '{edge.ToTargetId}' of node '{edge.ToInstanceId}' is already wired");
                }
            }

            outgoing[from].Add(to);
            inDegree[to]++;
        }

        int[] remaining = (int[])inDegree.Clone();
        Queue<int> ready = new();
        for (int i = 0; i < remaining.Length; i++)
        {
            if (remaining[i] == 0)
                ready.Enqueue(i);
        }

        int visited = 0;
        while (ready.Count > 0)
        {
            int node = ready.Dequeue();
            visited++;
            foreach (int next in outgoing[node])
            {
                if (--remaining[next] == 0)
                    ready.Enqueue(next);
            }
        }

        if (visited != nodeArray.Length)
        {
            IReadOnlyList<string> cycle = FindCycle(nodeArray, outgoing, remaining);
            string path = cycle.Count > 0 ? string.Join(" -> ", cycle) + " -> " + cycle[0] : "unresolved";
            throw new SceneValidationException($"the control graph has a cycle: {path}", cycle);
        }

        // Domain compatibility runs after cycle detection so walking upstream across Reroute chains always terminates.
        for (int e = 0; e < controlArray.Length; e++)
        {
            ControlEdge edge = controlArray[e];
            int from = indexById[edge.FromInstanceId];
            int to = indexById[edge.ToInstanceId];
            SceneNode toNode = nodeArray[to];

            PortKind fromPortKind = ResolveControlOutputPortKind(
                from, edge.FromPortId, nodeArray, indexById, controlArray, incomingRerouteEdge);

            if (toNode.Kind == NodeKind.Reroute)
                continue;

            bool targetedSignalPort = false;
            if ((toNode.Kind.IsControl() || toNode.Kind == NodeKind.Output)
                && ControlNodeCatalog.TryGetForNode(toNode, out ControlNodeDescriptor? toDesc)
                && toDesc.FindInput(edge.ToTargetId) is { } inPort)
            {
                targetedSignalPort = true;
                if (!ControlNodeCatalog.ArePortsCompatible(fromPortKind, inPort.Kind))
                {
                    throw new SceneValidationException(
                        $"incompatible port domains: '{edge.FromInstanceId}.{edge.FromPortId}' ({fromPortKind}) -> '{edge.ToInstanceId}.{edge.ToTargetId}' ({inPort.Kind})");
                }
            }

            if (toNode.Kind == NodeKind.Output && !targetedSignalPort)
                throw new SceneValidationException($"output node '{edge.ToInstanceId}' only accepts audio port edges");

            if (!targetedSignalPort && fromPortKind == PortKind.Spectrum)
            {
                throw new SceneValidationException(
                    $"spectrum output '{edge.FromInstanceId}.{edge.FromPortId}' cannot modulate parameter '{edge.ToInstanceId}.{edge.ToTargetId}'");
            }
        }
    }

    private static PortKind ResolveControlOutputPortKind(
        int nodeIndex,
        string portId,
        SceneNode[] nodeArray,
        Dictionary<string, int> indexById,
        ControlEdge[] controlArray,
        int[] incomingRerouteEdge)
    {
        int current = nodeIndex;
        string currentPort = portId;
        while (nodeArray[current].Kind == NodeKind.Reroute)
        {
            int incomingIdx = incomingRerouteEdge[current];
            if (incomingIdx < 0)
            {
                throw new SceneValidationException(
                    $"reroute node '{nodeArray[current].InstanceId}' has no incoming control edge");
            }

            ControlEdge incoming = controlArray[incomingIdx];
            current = indexById[incoming.FromInstanceId];
            currentPort = incoming.FromPortId;
        }

        SceneNode sourceNode = nodeArray[current];
        if (!ControlNodeCatalog.TryGetForNode(sourceNode, out ControlNodeDescriptor? fromDesc))
            return PortKind.Scalar;

        ControlPortDescriptor? outPort = fromDesc.FindOutput(currentPort);
        if (outPort is null)
        {
            throw new SceneValidationException(
                $"node '{sourceNode.InstanceId}' ({sourceNode.EffectId}) has no output port '{currentPort}'");
        }

        return outPort.Kind;
    }

    /// <summary>
    /// [Query] Names the cycle, in edge order, so the UI can highlight the cable the user has to cut. Walks
    /// only nodes that survived Kahn, restarting on a dead end: survivors are cycle nodes plus their
    /// descendants, and only the former can close a loop.
    /// </summary>
    private static IReadOnlyList<string> FindCycle(SceneNode[] nodes, List<int>[] outgoing, int[] remaining)
    {
        bool[] onCycle = new bool[nodes.Length];
        for (int i = 0; i < onCycle.Length; i++)
            onCycle[i] = remaining[i] > 0;

        byte[] state = new byte[nodes.Length]; // 0 = unvisited, 1 = visiting, 2 = visited
        int[] edgeCursor = new int[nodes.Length];
        int[] posInStack = new int[nodes.Length];
        List<int> stack = new();

        for (int start = 0; start < nodes.Length; start++)
        {
            if (!onCycle[start] || state[start] != 0)
                continue;

            stack.Clear();
            state[start] = 1;
            posInStack[start] = 0;
            edgeCursor[start] = 0;
            stack.Add(start);

            while (stack.Count > 0)
            {
                int current = stack[^1];
                List<int> nexts = outgoing[current];
                int cursor = edgeCursor[current];

                while (cursor < nexts.Count && !onCycle[nexts[cursor]])
                    cursor++;

                if (cursor >= nexts.Count)
                {
                    edgeCursor[current] = cursor;
                    state[current] = 2;
                    stack.RemoveAt(stack.Count - 1);
                    continue;
                }

                int next = nexts[cursor];
                edgeCursor[current] = cursor + 1;

                if (state[next] == 1)
                {
                    int begin = posInStack[next];
                    string[] cycle = new string[stack.Count - begin];
                    for (int i = begin; i < stack.Count; i++)
                        cycle[i - begin] = nodes[stack[i]].InstanceId;
                    return cycle;
                }

                if (state[next] == 0)
                {
                    state[next] = 1;
                    posInStack[next] = stack.Count;
                    edgeCursor[next] = 0;
                    stack.Add(next);
                }
            }
        }

        return Array.Empty<string>();
    }
}
