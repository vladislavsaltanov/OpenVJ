namespace OpenVJ.Core.Scene;

/// <summary>
/// Validated, immutable scene DAG. Construction is the only entry point, so every graph the compiler or the
/// scheduler sees is already acyclic, port-consistent and free of duplicate ids (parse, don't validate).
/// </summary>
public sealed class SceneGraph
{
    /// <summary><c>core.merge</c> accepts four input ports (spec §7.1: "2..4 входных потока").</summary>
    internal const int MergePortCount = 4;

    private SceneGraph(SceneNode[] nodes, SceneEdge[] edges)
    {
        Nodes = nodes;
        Edges = edges;
    }

    /// <summary>Legal empty scene: a bank slot with nothing wired yet.</summary>
    public static SceneGraph Empty { get; } = new(Array.Empty<SceneNode>(), Array.Empty<SceneEdge>());

    public IReadOnlyList<SceneNode> Nodes { get; }

    public IReadOnlyList<SceneEdge> Edges { get; }

    /// <summary>[Query] Number of input ports a node kind accepts; graph port indices are <c>0 .. count - 1</c>.</summary>
    internal static int PortCountOf(NodeKind kind) => kind == NodeKind.Merge ? MergePortCount : 1;

    /// <summary>
    /// [Query] Builds a graph or throws <see cref="SceneValidationException"/>: unique instance ids, existing
    /// edge endpoints, ports in range, one edge per port, no cycle. A scene without an output node is legal
    /// here — the compiler rejects it, because only the compiler knows what "presentable" means.
    /// </summary>
    public static SceneGraph Create(IEnumerable<SceneNode> nodes, IEnumerable<SceneEdge> edges)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(edges);

        SceneNode[] nodeArray = nodes.ToArray();
        SceneEdge[] edgeArray = edges.ToArray();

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
            if (node.Params is null)
                nodeArray[i] = node with { Params = SceneNode.EmptyParams };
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
        for (int e = 0; e < edgeArray.Length; e++)
        {
            int from = indexById[edgeArray[e].FromInstanceId];
            int to = indexById[edgeArray[e].ToInstanceId];
            if (nodeArray[from].Kind == NodeKind.Output)
                throw new SceneValidationException($"output node '{edgeArray[e].FromInstanceId}' cannot produce edges");
            if (nodeArray[to].Kind == NodeKind.Source)
                throw new SceneValidationException($"source node '{edgeArray[e].ToInstanceId}' cannot accept input edges");
        }

        return new SceneGraph(nodeArray, edgeArray);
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
