using OpenVJ.Control.Commands;
using OpenVJ.Core.Scene;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// Drives one scene DAG on the frame path: applies a compiled scene between frames, publishes this frame's source
/// textures and returns the terminal texture. No Skia type crosses the seam — the graph talks to the scheduler
/// through <see cref="IRenderContext"/> only, so the shell can be swapped without touching the engine.
/// </summary>
internal sealed class SceneRenderer : ISourceFrameProvider, IDisposable
{
    /// <summary>Capture id the reference scene's "Камера 1" node addresses (spec §5 F1).</summary>
    public const string CameraSourceId = "src.camera.1";

    /// <summary>Capture id the reference scene's "Фон камера" node addresses; one physical capture in this build.</summary>
    public const string BackgroundCameraSourceId = "src.camera.bg";

    /// <summary>
    /// Fixed source table: a scene addresses a handful of capture ids and <see cref="SetSource"/> fills it at the
    /// frame boundary, so a linear scan over those ids costs less than a dictionary hash and adds no allocation to
    /// the frame path. Ids are literals owned by the shell, hence <c>string.Equals(Ordinal)</c> and no comparer.
    /// </summary>
    private const int SourceCapacity = 8;

    private readonly IEffectHost _host;
    private readonly EffectRegistry _registry;
    private readonly GraphScheduler _scheduler;
    private readonly SourceEntry[] _sources = new SourceEntry[SourceCapacity];

    // The graph model the panel edits. Replaced, never mutated, so a UI read of Graph is always a consistent
    // snapshot of a validated scene.
    private SceneGraph _graph = SceneGraph.Empty;
    private int _sourceCount;
    private bool _editsPending;
    private bool _hasScene;
    private bool _disposed;

    /// <summary>Registry from the shipped catalog; used by the shell that wires no registry of its own.</summary>
    public SceneRenderer(SkiaRenderBackend backend, IEffectHost host)
        : this(backend, host, CatalogRegistry(host))
    {
    }

    /// <summary>
    /// <paramref name="registry"/> is the shell's catalog instance, so a later settings surface reads the same
    /// effect metadata the engine compiled.
    /// </summary>
    public SceneRenderer(SkiaRenderBackend backend, IEffectHost host, EffectRegistry registry)
    {
        // The backend is not driven directly — every GPU call travels through the IRenderContext the loop passes
        // to Render, and the host owns shader compilation — but a scene must never be built against no device.
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(registry);
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _registry = registry;
        _scheduler = new GraphScheduler(new SceneCompiler(registry, host));
        SetScene(ReferenceScene);
    }

    /// <summary>
    /// The mockup DAG (docs/reference/main-ui-concept.png): Камера 1 → Glitch, Фон камера → Cut out, both into
    /// Объединение (ports 1, 2), then Smear, then Выход 1.
    /// </summary>
    public static SceneGraph ReferenceScene { get; } = CreateReferenceScene();

    /// <summary>True when the live scene asks for the person mask (fx.cutout, fx.bg_replace).</summary>
    public bool RequiresPersonMask => _scheduler.Plan.RequiresPersonMask;

    /// <summary>Ring depth the live scene reads; 0 means no node samples history this frame.</summary>
    public int HistoryFramesRequired => _scheduler.Plan.HistoryFramesRequired;

    /// <summary>[Query] The scene the panel edits; the same node order the engine runs, so a node index is an address.</summary>
    public SceneGraph Graph => Volatile.Read(ref _graph);

    /// <summary>
    /// [Command] Compiles and applies a scene (frame boundary, between frames). A rejected scene keeps the previous
    /// graph running and is logged: a bad preset must not black the show out.
    /// </summary>
    public void SetScene(SceneGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (ApplyGraph(graph))
        {
            _host.Log($"scene applied: {_scheduler.Plan.Steps.Count} nodes, {_scheduler.Plan.SlotCount} slots, "
                + $"history {_scheduler.Plan.HistoryFramesRequired}");
        }
    }

    /// <summary>
    /// [Command] Render thread, frame boundary: stages one queued UI edit into the graph model. True when the model
    /// changed; the caller flushes once per frame, so a slider drag costs one rebuild per frame, not one per tick.
    /// </summary>
    public bool ApplyCommand(in FrameCommand command)
    {
        if (_disposed)
            return false;

        // ponytail: SetBypass and SetParam both rebuild the plan, because Enabled is baked into PlanStep and the
        // params are captured per runtime. The fine-grained path (mutable per-node override applied in place)
        // arrives with the automation lane; until then one rebuild per frame is the ceiling, and that is bounded.
        if (command.Kind is not (CommandKind.SetParam or CommandKind.SetBypass))
            return false; // the transport kinds arrive with the transport slice

        IReadOnlyList<SceneNode> nodes = _graph.Nodes;
        if ((uint)command.Slot >= (uint)nodes.Count)
            return false;

        SceneNode node = nodes[command.Slot];
        SceneNode edited = command.Kind == CommandKind.SetBypass
            ? node with { Enabled = command.Value >= 0.5f }
            : WithParam(node, command.ParamIndex, command.Value, command.Value2);

        if (edited == node)
            return false;

        SceneNode[] copy = new SceneNode[nodes.Count];
        for (int i = 0; i < copy.Length; i++)
            copy[i] = i == command.Slot ? edited : nodes[i];

        SceneGraph next;
        try
        {
            next = SceneGraph.Create(copy, _graph.Edges);
        }
        catch (SceneValidationException)
        {
            return false; // an edit that invalidates the graph is dropped: the running scene keeps rendering
        }

        Volatile.Write(ref _graph, next);
        _editsPending = true;
        return true;
    }

    /// <summary>[Command] Applies the staged edits once, at the frame boundary (render thread).</summary>
    public void FlushEdits()
    {
        if (!_editsPending || _disposed)
            return;

        _editsPending = false;
        ApplyGraph(_graph);
    }

    /// <summary>[Command] Publishes one source texture for the coming frame; an invalid ref means "not producing".</summary>
    public void SetSource(string sourceId, GpuTextureRef texture)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceId);

        for (int i = 0; i < _sourceCount; i++)
        {
            if (!string.Equals(_sources[i].Id, sourceId, StringComparison.Ordinal))
                continue;

            _sources[i] = new SourceEntry(sourceId, texture);
            return;
        }

        if (_sourceCount >= _sources.Length)
            return; // a scene with more sources than the table renders them black, never throws on the frame path

        _sources[_sourceCount++] = new SourceEntry(sourceId, texture);
    }

    /// <summary>
    /// [Command] Renders one frame and hands back the graph output. An invalid ref means "nothing to present"
    /// (no scene applied, or a scene that never had a usable source): the shell then falls back to its generator.
    /// </summary>
    public GpuTextureRef Render(in FrameContext ctx, IRenderContext render)
    {
        ArgumentNullException.ThrowIfNull(render);
        return _hasScene ? _scheduler.Execute(in ctx, render, this) : default;
    }

    /// <summary>[Query] Table scan; false for an unknown or non-producing source, which the engine reads as "keep the last frame".</summary>
    bool ISourceFrameProvider.TryGetSource(string sourceId, out GpuTextureRef texture)
    {
        for (int i = 0; i < _sourceCount; i++)
        {
            if (!string.Equals(_sources[i].Id, sourceId, StringComparison.Ordinal))
                continue;

            texture = _sources[i].Texture;
            return texture.IsValid;
        }

        texture = default;
        return false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _scheduler.Dispose();
        Array.Clear(_sources);
        _sourceCount = 0;
        _hasScene = false;
    }

    private static SceneGraph CreateReferenceScene()    {
        Dictionary<string, ParamValue> mergeParams = new(StringComparer.Ordinal)
        {
            ["blendMode"] = 0f, // BlendMode.Normal
            ["opacity"] = 1f,
            ["swapInputs"] = 0f,
        };

        return SceneGraph.Create(
            [
                new SceneNode("n_cam1", NodeKind.Source, CameraSourceId, Enabled: true, SceneNode.EmptyParams),
                new SceneNode("n_bg", NodeKind.Source, BackgroundCameraSourceId, Enabled: true, SceneNode.EmptyParams),
                new SceneNode("n_glitch", NodeKind.Effect, "fx.rgb_shift", Enabled: true, SceneNode.EmptyParams),
                new SceneNode("n_cutout", NodeKind.Effect, "fx.cutout", Enabled: true, SceneNode.EmptyParams),
                new SceneNode("n_merge", NodeKind.Merge, "core.merge", Enabled: true, mergeParams),
                new SceneNode("n_smear", NodeKind.Effect, "fx.trails", Enabled: true, SceneNode.EmptyParams),
                new SceneNode("n_out", NodeKind.Output, "core.output", Enabled: true, SceneNode.EmptyParams),
            ],
            [
                new SceneEdge("n_cam1", "n_glitch", 0),
                new SceneEdge("n_bg", "n_cutout", 0),
                new SceneEdge("n_glitch", "n_merge", 0),
                new SceneEdge("n_cutout", "n_merge", 1),
                new SceneEdge("n_merge", "n_smear", 0),
                new SceneEdge("n_smear", "n_out", 0),
            ]);
    }

    private static EffectRegistry CatalogRegistry(IEffectHost host)
    {
        ArgumentNullException.ThrowIfNull(host);

        EffectRegistry registry = new();
        foreach (IEffect effect in EffectCatalog.CreateAll(host))
            registry.Register(effect);
        return registry;
    }

    /// <summary>[Command] Applies a validated graph or keeps the previous one; false when the engine rejected it.</summary>
    private bool ApplyGraph(SceneGraph graph)
    {
        try
        {
            _scheduler.Apply(graph);
            Volatile.Write(ref _graph, graph);
            _editsPending = false;
            _hasScene = true;
            return true;
        }
        catch (Exception exception)
        {
            // A scene is user data: compiling it or instantiating an effect can fail, and the frame loop must
            // survive either way (degrade, never fail).
            _host.Log($"scene rejected, keeping the previous one: {exception.Message}");
            return false;
        }
    }

    /// <summary>
    /// [Query] One node with one uniform slot replaced. <paramref name="slot"/> addresses the node's flattened
    /// declaration slots (Float=1, Vec2=2, ...), and a <see cref="float.NaN"/> second value leaves the sibling
    /// component untouched.
    /// </summary>
    private SceneNode WithParam(SceneNode node, int slot, float value, float second)
    {
        if (!_registry.TryGet(node.EffectId, out IEffect effect))
            return node;

        int first = 0;
        for (int i = 0; i < effect.Params.Count; i++)
        {
            EffectParam declaration = effect.Params[i];
            int width = ParamValue.SlotCountOf(declaration.Type);
            if (width == 0)
                continue; // Texture/Curve carry no uniform slot

            if (slot >= first && slot < first + width)
            {
                ParamValue current = node.Params.TryGetValue(declaration.Id, out ParamValue stored)
                    ? stored
                    : ParamLayout.ToParamValue(declaration.Default);
                ParamValue updated = ReplaceComponent(current, slot - first, value, second, width);
                if (updated == current)
                    return node;

                Dictionary<string, ParamValue> parameters = new(node.Params.Count + 1, StringComparer.Ordinal);
                foreach (KeyValuePair<string, ParamValue> pair in node.Params)
                    parameters[pair.Key] = pair.Value;
                parameters[declaration.Id] = updated;
                return node with { Params = parameters };
            }

            first += width;
        }

        return node;
    }

    private static ParamValue ReplaceComponent(ParamValue current, int component, float value, float second,
        int width)
    {
        bool hasSecond = !float.IsNaN(second);
        return component switch
        {
            0 => new ParamValue(value, hasSecond && width > 1 ? second : current.Y, current.Z, current.W),
            1 => new ParamValue(current.X, value, current.Z, current.W),
            2 => new ParamValue(current.X, current.Y, value, current.W),
            _ => new ParamValue(current.X, current.Y, current.Z, value),
        };
    }

    private readonly record struct SourceEntry(string Id, GpuTextureRef Texture);
}
