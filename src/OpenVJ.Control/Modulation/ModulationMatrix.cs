using OpenVJ.Control.Transport;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Control.Modulation;

/// <summary>
/// Turns a preset's modulation routes into per-node offsets (spec §7.3). Addresses are resolved once, when a bank
/// loads, into one flat table indexed by graph node, so the frame path is a bounded loop of struct reads: no
/// allocation, no LINQ, no dictionary lookup and no exception.
/// <para>
/// The beat is read once per <see cref="FrameContext.FrameIndex"/> and cached, so every node of one frame sees an
/// identical phase and an offline render with fixed timesteps is reproducible. Runs on the render thread.
/// </para>
/// </summary>
public sealed class ModulationMatrix : IParamModulator
{
    private readonly ITransportClock _clock;

    private CompiledTable _table = CompiledTable.Empty;
    private IReadOnlyList<Modulator> _source = Array.Empty<Modulator>();

    // Render-thread cache: one transport read per frame, shared by every node.
    private long _cachedFrameIndex = -1;
    private BeatState _cachedBeat;

    public ModulationMatrix(ITransportClock clock)
        => _clock = clock ?? throw new ArgumentNullException(nameof(clock));

    /// <summary>[Query] The routes as given, unknown addresses included: the preset writer stores what was shown.</summary>
    public IReadOnlyList<Modulator> Source => Volatile.Read(ref _source);

    /// <summary>
    /// [Command] Replaces the routes between frames. <paramref name="catalog"/> supplies the declarations that turn
    /// a param id into a declaration index; an address that names no node, no param or no uniform slot is skipped.
    /// </summary>
    public void SetModulators(SceneGraph graph, IReadOnlyList<IEffect> catalog, IReadOnlyList<Modulator> modulators)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(modulators);

        CompiledTable table = Compile(graph, catalog, modulators);
        Volatile.Write(ref _table, table);
        Volatile.Write(ref _source, modulators);
    }

    public void Modulate(int nodeIndex, ParamLayout layout, Span<ParamValue> values, in FrameContext ctx)
    {
        CompiledTable table = Volatile.Read(ref _table);
        if ((uint)nodeIndex >= (uint)(table.Start.Length - 1))
            return;

        int begin = table.Start[nodeIndex];
        int end = table.Start[nodeIndex + 1];
        if (begin == end)
            return;

        BeatState beat = BeatFor(in ctx);
        for (int i = begin; i < end; i++)
        {
            Route route = table.Routes[i];
            // A layout rebuilt since the routes were compiled would make ClampTo throw; skip instead.
            if ((uint)route.ParamIndex >= (uint)layout.Count || route.ParamIndex >= values.Length)
                continue;

            // Tempo-synced routes ride the transport grid, the rest the render clock; rate is cycles per unit.
            double cycles = (route.TempoSynced ? beat.ContinuousBeats : ctx.TimeSeconds) * route.RateHz;
            long cycleIndex = (long)Math.Floor(cycles);
            double phase = cycles - cycleIndex;
            float offset = (float)(Lfo.Evaluate(route.Shape, phase, cycleIndex) * route.HalfSpan);

            values[route.ParamIndex] = layout.ClampTo(route.ParamIndex,
                AddOffset(values[route.ParamIndex], route.Component, offset));
        }
    }

    /// <summary>[Query] Transport state for this frame; one clock read, however many nodes ask.</summary>
    private BeatState BeatFor(in FrameContext ctx)
    {
        if (ctx.FrameIndex != _cachedFrameIndex)
        {
            _cachedBeat = _clock.CurrentBeat;
            _cachedFrameIndex = ctx.FrameIndex;
        }

        return _cachedBeat;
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
        IReadOnlyList<Modulator> modulators)
    {
        IReadOnlyList<SceneNode> nodes = graph.Nodes;
        int nodeCount = nodes.Count;
        int limit = modulators.Count;

        Route[] resolved = new Route[limit];
        int[] owner = new int[limit];
        int found = 0;
        for (int i = 0; i < limit; i++)
        {
            if (!TryResolve(nodes, catalog, modulators[i], out int node, out Route route))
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
        Route[] routes = new Route[found];
        for (int i = 0; i < found; i++)
            routes[cursor[owner[i]]++] = resolved[i];

        return new CompiledTable(start, routes);
    }

    private static bool TryResolve(IReadOnlyList<SceneNode> nodes, IReadOnlyList<IEffect> catalog,
        Modulator modulator, out int nodeIndex, out Route route)
    {
        nodeIndex = -1;
        route = default;
        if (modulator is null || string.IsNullOrEmpty(modulator.TargetAddress))
            return false;

        int split = modulator.TargetAddress.IndexOf('/');
        if (split <= 0 || split == modulator.TargetAddress.Length - 1)
            return false;

        string instanceId = modulator.TargetAddress[..split];
        string paramId = modulator.TargetAddress[(split + 1)..];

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
        if (effect is null || !double.IsFinite(modulator.RateHz) || !float.IsFinite(modulator.Depth))
            return false;

        ParamLayout layout = new(effect.Params);
        int index = layout.IndexOf(paramId);
        if (index < 0)
            return false;

        ParamDescriptor descriptor = layout.Describe(index);
        if (descriptor.SlotCount <= 0 || modulator.Component < 0 || modulator.Component >= descriptor.SlotCount)
            return false; // Texture/Curve carry no uniform slot, and a narrower declaration has no such component

        route = new Route(index, modulator.Component, modulator.Shape, modulator.RateHz,
            modulator.Depth * (descriptor.Max - descriptor.Min) * 0.5f, modulator.TempoSynced);
        return true;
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
        public static CompiledTable Empty { get; } = new(new int[1], Array.Empty<Route>());

        public int[] Start { get; } = start;

        public Route[] Routes { get; } = routes;
    }

    /// <summary>One resolved route: everything the frame path needs, with the range already folded into the span.</summary>
    private readonly record struct Route(
        int ParamIndex,
        int Component,
        LfoShape Shape,
        double RateHz,
        float HalfSpan,
        bool TempoSynced);
}
