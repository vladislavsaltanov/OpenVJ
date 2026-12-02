using OpenVJ.Control.Transport;
using OpenVJ.Core.Modulation;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Control.Modulation;

/// <summary>
/// Applies a bank's <see cref="ModSource"/>es and <see cref="ModRoute"/>s as per-node offsets (spec §7.3 and
/// phase-1 modulation v2). Addresses and source ids are resolved once, when a bank loads, into one flat table
/// indexed by graph node; every source is then resolved once per frame into a preallocated array, so fan-out is
/// free: N routes reading one LFO cost one evaluation, zero allocation, no dictionary and no exception.
/// <para>
/// Per route the pipeline is fixed for every kind: normalized <c>0..1</c> value → <c>[RangeMin, RangeMax]</c> window
/// → <see cref="ModCurve"/> → bipolar <c>-1..1</c> / unipolar <c>0..1</c> → <c>* Depth * (Max-Min) * (Bipolar ? 0.5
/// : 1)</c> → added to the resolved component → <c>ParamLayout.ClampTo</c>. A route whose source cannot produce this
/// frame contributes nothing, so a missing analyzer or controller degrades the look instead of freezing it.
/// </para>
/// <para>
/// Runs on the render thread. <see cref="SetRoutes"/> and <see cref="Input"/> are set between frames; the compiled
/// table is swapped whole with <see cref="Volatile"/>, so a frame always sees one coherent set of routes.
/// </para>
/// </summary>
public sealed class ModulationMatrix : IParamModulator
{
    private readonly SourceResolver _resolver;
    private readonly ControlGraphEvaluator _controlGraph;

    private CompiledTable _table = CompiledTable.Empty;
    private IReadOnlyList<ModRoute> _routeSource = Array.Empty<ModRoute>();

    public ModulationMatrix(ITransportClock clock, string deckTag = "A")
    {
        _resolver = new SourceResolver(clock);
        _controlGraph = new ControlGraphEvaluator(clock, deckTag);
    }

    /// <summary>[Query] The sources in index order, sanitised, exactly as the frame path reads them.</summary>
    public IReadOnlyList<ModSource> Sources => _resolver.Sources;

    /// <summary>[Query] The routes as given, unknown addresses and unknown sources included: the preset writer stores what was shown.</summary>
    public IReadOnlyList<ModRoute> Routes => Volatile.Read(ref _routeSource);

    /// <summary>[Query] Compiled evaluator for modular control nodes and <see cref="ControlEdge"/>s in the scene graph.</summary>
    public ControlGraphEvaluator ControlGraph => _controlGraph;

    /// <summary>[Command] Audio bands and MIDI values, settable from any thread between frames; null means "no probe".</summary>
    public IModulationInput? Input
    {
        get => _resolver.Input;
        set
        {
            _resolver.Input = value;
            _controlGraph.Input = value;
        }
    }

    /// <summary>
    /// [Command] Binds a bank's sources, routes, and modular control subgraph between frames.
    /// </summary>
    public void SetRoutes(SceneGraph graph, IReadOnlyList<IEffect> catalog, IReadOnlyList<ModSource> sources,
        IReadOnlyList<ModRoute> routes)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(routes);

        _resolver.Bind(sources);
        CompiledTable table = Compile(graph, catalog, _resolver.Sources, routes);
        Volatile.Write(ref _table, table);
        Volatile.Write(ref _routeSource, routes);
        _controlGraph.Compile(graph, catalog);
    }

    /// <summary>[Command] Updates modular control node params/bypass in place without resetting phases or envelopes.</summary>
    public bool UpdateControlParams(SceneGraph graph) => _controlGraph.UpdateNodeParams(graph);

    /// <summary>[Command] Evaluates standalone modular control nodes even when no video effect consumes them yet.</summary>
    public void EvaluateControlGraph(in FrameContext ctx) => _controlGraph.Evaluate(in ctx);

    public void Modulate(int nodeIndex, ParamLayout layout, Span<ParamValue> values, in FrameContext ctx)
    {
        CompiledTable table = Volatile.Read(ref _table);
        if ((uint)nodeIndex < (uint)(table.Start.Length - 1))
        {
            int begin = table.Start[nodeIndex];
            int end = table.Start[nodeIndex + 1];
            if (begin != end)
            {
                // One resolution for the whole frame: every route below reads the same values and the same beat.
                _resolver.Resolve(in ctx);
                ReadOnlySpan<float> resolved = _resolver.Values;
                ReadOnlySpan<bool> producing = _resolver.Validity;

                for (int i = begin; i < end; i++)
                {
                    Route route = table.Routes[i];
                    if ((uint)route.SourceIndex >= (uint)producing.Length || !producing[route.SourceIndex])
                        continue; // no analyzer, no controller, or a gated-to-silence band: no contribution

                    // A layout rebuilt since the routes were compiled would make ClampTo throw; skip instead.
                    if ((uint)route.ParamIndex >= (uint)layout.Count || route.ParamIndex >= values.Length)
                        continue;

                    float windowed = ModMap.Window(resolved[route.SourceIndex], route.RangeMin, route.RangeMax);
                    float offset = ModMap.Signed(ModMap.Apply(route.Curve, windowed), route.Bipolar) * route.Scale;
                    values[route.ParamIndex] = layout.ClampTo(route.ParamIndex,
                        AddOffset(values[route.ParamIndex], route.Component, offset));
                }
            }
        }

        _controlGraph.ModulateVideoNode(nodeIndex, layout, values, in ctx);
    }

    private static ParamValue AddOffset(ParamValue value, int component, float offset) => component switch
    {
        0 => new ParamValue(value.X + offset, value.Y, value.Z, value.W),
        1 => new ParamValue(value.X, value.Y + offset, value.Z, value.W),
        2 => new ParamValue(value.X, value.Y, value.Z + offset, value.W),
        _ => new ParamValue(value.X, value.Y, value.Z, value.W + offset),
    };

    /// <summary>
    /// [Query] Buckets the routes by graph node into one flat array: node <c>n</c> owns
    /// <c>Routes[Start[n]..Start[n + 1])</c>. Unknown addresses are counted out here, never on the frame path.
    /// </summary>
    private static CompiledTable Compile(SceneGraph graph, IReadOnlyList<IEffect> catalog,
        IReadOnlyList<ModSource> sources, IReadOnlyList<ModRoute> routes)
    {
        if (graph.Nodes.Count == 0)
            return CompiledTable.Empty;

        IReadOnlyList<SceneNode> nodes = graph.Nodes;
        int nodeCount = nodes.Count;
        int limit = routes.Count;

        Route[] resolved = new Route[limit];
        int[] owner = new int[limit];
        int found = 0;
        for (int i = 0; i < limit; i++)
        {
            if (!TryResolve(nodes, catalog, sources, routes[i], out int node, out Route route))
                continue;

            resolved[found] = route;
            owner[found] = node;
            found++;
        }

        int[] start = new int[nodeCount + 1];
        for (int i = 0; i < found; i++)
            start[owner[i] + 1]++;

        for (int i = 1; i <= nodeCount; i++)
            start[i] += start[i - 1];

        int[] cursor = (int[])start.Clone();
        Route[] compiled = new Route[found];
        for (int i = 0; i < found; i++)
            compiled[cursor[owner[i]]++] = resolved[i];

        return new CompiledTable(start, compiled);
    }

    /// <summary>[Query] Resolves one route's address and source; false drops it from the frame table.</summary>
    private static bool TryResolve(IReadOnlyList<SceneNode> nodes, IReadOnlyList<IEffect> catalog,
        IReadOnlyList<ModSource> sources, ModRoute route, out int nodeIndex, out Route resolved)
    {
        nodeIndex = -1;
        resolved = default;
        if (route is null || string.IsNullOrEmpty(route.SourceId) || string.IsNullOrEmpty(route.TargetAddress))
            return false;

        int sourceIndex = IndexOfSource(sources, route.SourceId);
        if (sourceIndex < 0)
            return false; // a route to a deleted source is dropped like an unknown address

        int split = route.TargetAddress.IndexOf('/');
        if (split <= 0 || split == route.TargetAddress.Length - 1)
            return false;

        string instanceId = route.TargetAddress[..split];
        string paramId = route.TargetAddress[(split + 1)..];

        for (int i = 0; i < nodes.Count; i++)
        {
            if (!string.Equals(nodes[i].InstanceId, instanceId, StringComparison.Ordinal))
                continue;
            nodeIndex = i;
            break;
        }

        if (nodeIndex < 0)
            return false;

        IEffect? effect = FindEffect(catalog, nodes[nodeIndex].EffectId);
        if (effect is null)
            return false;

        ParamLayout layout = new(effect.Params);
        int index = layout.IndexOf(paramId);
        if (index < 0)
            return false;

        ParamDescriptor descriptor = layout.Describe(index);
        if (descriptor.SlotCount <= 0 || route.Component < 0 || route.Component >= descriptor.SlotCount)
            return false; // Texture/Curve carry no uniform slot, and a narrower declaration has no such component

        if (!float.IsFinite(route.Depth) || !float.IsFinite(route.RangeMin) || !float.IsFinite(route.RangeMax))
            return false;

        // Depth and the declared span are folded in once: the frame path only multiplies by the signed curve value.
        float scale = ModMap.Scale(route.Depth, descriptor.Max - descriptor.Min, route.Bipolar);
        if (!float.IsFinite(scale))
            return false;

        resolved = new Route(sourceIndex, index, route.Component, scale, route.RangeMin, route.RangeMax,
            route.Curve, route.Bipolar);
        return true;
    }

    private static int IndexOfSource(IReadOnlyList<ModSource> sources, string sourceId)
    {
        for (int i = 0; i < sources.Count; i++)
        {
            ModSource? candidate = sources[i];
            if (candidate is not null && string.Equals(candidate.Id, sourceId, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    private static IEffect? FindEffect(IReadOnlyList<IEffect> catalog, string effectId)
    {
        for (int i = 0; i < catalog.Count; i++)
        {
            IEffect candidate = catalog[i];
            if (candidate is not null && string.Equals(candidate.Id, effectId, StringComparison.Ordinal))
                return candidate;
        }

        return null;
    }

    /// <summary>Immutable route table; swapped whole, so the frame path always sees one coherent set of routes.</summary>
    private sealed class CompiledTable(int[] start, Route[] routes)
    {
        public static CompiledTable Empty { get; } = new([0], Array.Empty<Route>());

        public int[] Start { get; } = start;

        public Route[] Routes { get; } = routes;
    }

    /// <summary>One resolved route: everything the frame path needs, with depth and declared span already folded in.</summary>
    private readonly record struct Route(
        int SourceIndex,
        int ParamIndex,
        int Component,
        float Scale,
        float RangeMin,
        float RangeMax,
        ModCurve Curve,
        bool Bipolar);
}
