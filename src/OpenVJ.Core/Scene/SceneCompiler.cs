using OpenVJ.Plugin.Contract;

namespace OpenVJ.Core.Scene;

/// <summary>
/// Compiles a validated scene into an <see cref="ExecutionPlan"/> (spec §6.2.3, §6.3). Runs on the UI thread
/// between frames: the frame path only walks the resulting arrays, it never sorts, allocates or looks up.
/// </summary>
public sealed class SceneCompiler
{
    public SceneCompiler(EffectRegistry registry, IEffectHost host)
    {
        Registry = registry ?? throw new ArgumentNullException(nameof(registry));
        Host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public EffectRegistry Registry { get; }

    /// <summary>Handed to <see cref="IEffect.Create"/> when the scheduler builds instances; compilation itself is metadata-only.</summary>
    public IEffectHost Host { get; }

    /// <summary>[Query] Graph to plan; throws <see cref="SceneValidationException"/> for a scene that cannot render.</summary>
    public ExecutionPlan Compile(SceneGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);

        IReadOnlyList<SceneNode> nodes = graph.Nodes;
        IReadOnlyList<SceneEdge> edges = graph.Edges;
        int count = nodes.Count;

        // Two output nodes are legal: the first in node order is the terminal one, the rest keep their wiring
        // so a scene toggle does not have to rebuild cables, but they are not presented.
        int outputNode = -1;
        for (int i = 0; i < count; i++)
        {
            if (nodes[i].Kind != NodeKind.Output)
                continue;
            outputNode = i;
            break;
        }

        if (outputNode < 0)
            throw new SceneValidationException("the scene has no output node, so there is nothing to present");

        Dictionary<string, int> indexById = new(count, StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
            indexById[nodes[i].InstanceId] = i;

        // An unknown effect/control id is a scene error, reported here (between frames) instead of silently
        // bypassing a node the user believes is running.
        Dictionary<string, int> effectPortCount = new(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            SceneNode node = nodes[i];
            if (node.Kind == NodeKind.Effect)
            {
                if (!Registry.TryGet(node.EffectId, out IEffect effect))
                    throw new SceneValidationException($"node '{node.InstanceId}' uses unknown effect '{node.EffectId}'");
                effectPortCount[node.InstanceId] = Math.Clamp(effect.InputPorts.Count, 1, SceneGraph.MaxVideoInputPorts);
            }
            if (node.Kind.IsControl() && !ControlNodeCatalog.TryGet(node.EffectId, out _))
                throw new SceneValidationException($"node '{node.InstanceId}' uses unknown control type '{node.EffectId}'");
        }

        int[] rerouteInput = new int[count];
        Array.Fill(rerouteInput, -1);
        for (int i = 0; i < edges.Count; i++)
        {
            SceneEdge edge = edges[i];
            int to = indexById[edge.ToInstanceId];
            if (nodes[to].Kind == NodeKind.Reroute && edge.ToPort == 0)
                rerouteInput[to] = indexById[edge.FromInstanceId];
        }

        // Collapse video Reroute nodes so ExecutionPlan steps and GPU slot lifetimes see zero extra passes.
        List<int> activeNodeList = new(count);
        int[] activeIndexOfNode = new int[count];
        Array.Fill(activeIndexOfNode, -1);
        for (int i = 0; i < count; i++)
        {
            if (nodes[i].Kind == NodeKind.Reroute)
                continue;

            activeIndexOfNode[i] = activeNodeList.Count;
            activeNodeList.Add(i);
        }

        int activeCount = activeNodeList.Count;
        int[] activeOrder = TopologicalOrder(activeNodeList, activeIndexOfNode, nodes, edges, indexById, rerouteInput);

        int[] stepOfNode = new int[count];
        Array.Fill(stepOfNode, -1);
        for (int step = 0; step < activeCount; step++)
            stepOfNode[activeNodeList[activeOrder[step]]] = step;

        int[] lastConsumer = new int[activeCount];
        for (int step = 0; step < activeCount; step++)
            lastConsumer[step] = step;

        foreach (SceneEdge edge in edges)
        {
            int toNode = indexById[edge.ToInstanceId];
            if (nodes[toNode].Kind == NodeKind.Reroute)
                continue;

            if (nodes[toNode].Kind == NodeKind.Effect)
            {
                int allowed = effectPortCount[nodes[toNode].InstanceId];
                if (edge.ToPort < 0 || edge.ToPort >= allowed)
                {
                    throw new SceneValidationException(
                        $"node '{edge.ToInstanceId}' ({nodes[toNode].EffectId}) has {allowed} input port(s), so port {edge.ToPort} does not exist");
                }
            }

            int resolvedFrom = ResolveVideoProducer(indexById[edge.FromInstanceId], nodes, rerouteInput);
            if (resolvedFrom < 0)
                continue;

            int producer = stepOfNode[resolvedFrom];
            int consumer = stepOfNode[toNode];
            if (consumer > lastConsumer[producer])
                lastConsumer[producer] = consumer;
        }

        int[][] inputsByStep = new int[activeCount][];
        for (int step = 0; step < activeCount; step++)
        {
            SceneNode stepNode = nodes[activeNodeList[activeOrder[step]]];
            int portCount = stepNode.Kind == NodeKind.Effect
                ? effectPortCount[stepNode.InstanceId]
                : SceneGraph.PortCountOf(stepNode.Kind);
            int[] inputs = new int[portCount];
            Array.Fill(inputs, -1);
            inputsByStep[step] = inputs;
        }

        foreach (SceneEdge edge in edges)
        {
            int toNode = indexById[edge.ToInstanceId];
            if (nodes[toNode].Kind == NodeKind.Reroute)
                continue;

            int resolvedFrom = ResolveVideoProducer(indexById[edge.FromInstanceId], nodes, rerouteInput);
            if (resolvedFrom < 0)
                continue;

            int to = stepOfNode[toNode];
            int from = stepOfNode[resolvedFrom];
            inputsByStep[to][edge.ToPort] = from;
        }

        int outputStep = stepOfNode[outputNode];
        int terminalProducerStep = -1;
        foreach (int input in inputsByStep[outputStep])
        {
            if (input >= 0)
            {
                terminalProducerStep = input;
                break;
            }
        }

        // Pin the terminal producer's output slot through the end of execution so later disconnected/secondary-output
        // steps cannot reuse and overwrite the graph's final frame texture.
        if (terminalProducerStep >= 0)
            lastConsumer[terminalProducerStep] = activeCount - 1;

        (int[] slotOfStep, int slotCount) = AllocateSlots(nodes, activeNodeList, activeOrder, lastConsumer);

        PlanStep[] steps = new PlanStep[activeCount];
        for (int step = 0; step < activeCount; step++)
        {
            int nodeIdx = activeNodeList[activeOrder[step]];
            SceneNode node = nodes[nodeIdx];
            steps[step] = new PlanStep(
                nodeIdx, node.Kind, node.InstanceId, node.EffectId, node.Enabled,
                inputsByStep[step], slotOfStep[step],
                RequiresPersonMask: false, HistoryFramesRequired: 0);
        }

        int terminalSlot = terminalProducerStep >= 0 ? steps[terminalProducerStep].OutputSlot : -1;

        return new ExecutionPlan(steps, terminalSlot, slotCount, count);
    }

    private static int ResolveVideoProducer(int nodeIndex, IReadOnlyList<SceneNode> nodes, int[] rerouteInput)
    {
        int current = nodeIndex;
        int hops = 0;
        while (current >= 0 && nodes[current].Kind == NodeKind.Reroute)
        {
            if (++hops > nodes.Count)
                throw new SceneValidationException("the scene has a reroute cycle");
            current = rerouteInput[current];
        }

        return current;
    }

    /// <summary>
    /// Kahn, always taking the lowest ready node index: the same graph yields the same plan, which keeps
    /// presets reproducible and golden-frame tests meaningful.
    /// </summary>
    private static int[] TopologicalOrder(
        List<int> activeNodes,
        int[] activeIndexOfNode,
        IReadOnlyList<SceneNode> nodes,
        IReadOnlyList<SceneEdge> edges,
        Dictionary<string, int> indexById,
        int[] rerouteInput)
    {
        int count = activeNodes.Count;
        List<int>[] outgoing = new List<int>[count];
        int[] inDegree = new int[count];
        for (int i = 0; i < count; i++)
            outgoing[i] = new List<int>();

        foreach (SceneEdge edge in edges)
        {
            int toNode = indexById[edge.ToInstanceId];
            if (nodes[toNode].Kind == NodeKind.Reroute)
                continue;

            int resolvedFrom = ResolveVideoProducer(indexById[edge.FromInstanceId], nodes, rerouteInput);
            if (resolvedFrom < 0)
                continue;

            int fromActive = activeIndexOfNode[resolvedFrom];
            int toActive = activeIndexOfNode[toNode];
            outgoing[fromActive].Add(toActive);
            inDegree[toActive]++;
        }

        PriorityQueue<int, int> ready = new();
        for (int i = 0; i < count; i++)
        {
            if (inDegree[i] == 0)
                ready.Enqueue(i, activeNodes[i]);
        }

        int[] order = new int[count];
        int filled = 0;
        while (ready.TryDequeue(out int activeIdx, out _))
        {
            order[filled++] = activeIdx;
            foreach (int next in outgoing[activeIdx])
            {
                if (--inDegree[next] == 0)
                    ready.Enqueue(next, activeNodes[next]);
            }
        }

        // SceneGraph.Create already rejects cycles; this guards a future graph source that skips validation.
        if (filled != count)
            throw new SceneValidationException("the scene has a cycle");

        return order;
    }

    /// <summary>
    /// One output slot per non-terminal node, reused as soon as the last consumer of the previous writer has
    /// run. The count is the high-water mark of simultaneously live slots, never the step count, so a long
    /// chain costs two textures instead of one per node.
    /// </summary>
    private static (int[] SlotOfStep, int SlotCount) AllocateSlots(
        IReadOnlyList<SceneNode> nodes, List<int> activeNodes, int[] order, int[] lastConsumer)
    {
        int count = order.Length;
        int[] slotOfStep = new int[count];
        Array.Fill(slotOfStep, -1);

        int[] freeAt = new int[count];
        int slotCount = 0;

        for (int step = 0; step < count; step++)
        {
            NodeKind kind = nodes[activeNodes[order[step]]].Kind;
            if (kind == NodeKind.Output || kind.IsControl())
                continue; // output and control nodes produce no GPU texture slot

            if (kind == NodeKind.Source)
            {
                // A source slot aliases the capture texture instead of owning a rented one (zero copy), so it
                // must stay alias-only: parking its free time at int.MaxValue keeps later writers out of it.
                slotOfStep[step] = slotCount;
                freeAt[slotCount] = int.MaxValue;
                slotCount++;
                continue;
            }

            int slot = -1;
            for (int candidate = 0; candidate < slotCount; candidate++)
            {
                if (freeAt[candidate] < step)
                {
                    slot = candidate;
                    break;
                }
            }

            if (slot < 0)
                slot = slotCount++;

            freeAt[slot] = lastConsumer[step];
            slotOfStep[step] = slot;
        }

        return (slotOfStep, slotCount);
    }
}
