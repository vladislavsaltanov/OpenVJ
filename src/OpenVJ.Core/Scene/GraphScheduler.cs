using OpenVJ.Plugin.Contract;

namespace OpenVJ.Core.Scene;

/// <summary>
/// Drives an <see cref="ExecutionPlan"/> against an <see cref="IRenderContext"/>: one rented texture per slot,
/// one <c>SetParams</c> per instance per frame, and the degrade rules of spec §2.3.2 on the frame path (missing
/// source, bypassed node, partially wired or empty merge never throw). No allocation per frame, no LINQ.
/// </summary>
public sealed class GraphScheduler : IDisposable
{
    /// <summary>Fallback render size for a scene that never had a source (generator-only bank).</summary>
    private const int DefaultFrameWidth = 1280;

    private const int DefaultFrameHeight = 720;

    /// <summary>History ring depth (spec §6.2.4: sixteen textures, each one frame older).</summary>
    private const int MaxHistoryFrames = 16;

    private readonly SceneCompiler _compiler;
    private readonly string _deckTag;

    private ExecutionPlan _plan = ExecutionPlan.Empty;
    private NodeRuntime[] _runtimes = Array.Empty<NodeRuntime>();
    private GpuTextureRef[] _slots = Array.Empty<GpuTextureRef>();

    /// <summary>Physical rented texture per slot, never overwritten by aliasing: writers always draw here,
    /// readers go through <see cref="_slots"/> (which may alias a bypassed step's input).</summary>
    private GpuTextureRef[] _rentedSlots = Array.Empty<GpuTextureRef>();

    /// <summary>Per-step passthrough-alias safety, computed at compile time (see ComputeAliasSafety).</summary>
    private bool[] _aliasSafe = Array.Empty<bool>();

    private GpuTextureRef[] _sourceTextures = Array.Empty<GpuTextureRef>();
    private bool[] _rentSlot = Array.Empty<bool>();

    /// <summary>Per-step compile-time flag: effect category is Generator (renders without an input picture).</summary>
    private bool[] _stepGenerates = Array.Empty<bool>();

    /// <summary>Per-step frame flag: a real picture reaches this step's output (source/generator-backed). Steps
    /// without one render transparent black instead of letting effects invent artifacts from an empty input.</summary>
    private bool[] _stepHasPicture = Array.Empty<bool>();
    private int _frameWidth;
    private int _frameHeight;
    private int _initializedWidth;
    private int _initializedHeight;
    private bool _disposed;

    public GraphScheduler(SceneCompiler compiler, string deckTag = "")
    {
        _compiler = compiler ?? throw new ArgumentNullException(nameof(compiler));
        _deckTag = deckTag ?? string.Empty;
    }

    public ExecutionPlan Plan => Volatile.Read(ref _plan);

    /// <summary>
    /// [Command] Modulation applied to every effect step after the layout resolve, before the instance sees its
    /// values (spec §7.3). Set between frames; null means the scene runs unmodulated.
    /// </summary>
    public IParamModulator? Modulator { get; set; }

    /// <summary>
    /// [Command] Optional render-thread hook fired synchronously right after a video step writes its output
    /// slot, before the next step can reuse that slot (slots are ping-ponged: a long chain costs two textures,
    /// so reading a step's output after the frame would show whatever later writer landed in its slot). The
    /// node-preview pump captures the hovered node's thumbnail here, while the texture still holds that node's
    /// own pixels. Must not throw.
    /// </summary>
    public Action<string, GpuTextureRef>? StepOutputHook { get; set; }

    /// <summary>
    /// [Command] Compiles the scene and rebuilds its instances (UI thread, between frames). A rejected scene
    /// leaves the previous plan and its instances running, so a bad preset cannot black the output.
    /// </summary>
    public void Apply(SceneGraph graph) => ApplyCore(graph, preserveInstances: false);

    /// <summary>
    /// [Command] Compiles an updated topology while keeping live <see cref="IEffectInstance"/> instances (and
    /// stateful phase/history accumulators) for surviving nodes whose id, effect type, and assets are unchanged.
    /// </summary>
    public void ApplyPreservingInstances(SceneGraph graph) => ApplyCore(graph, preserveInstances: true);

    private void ApplyCore(SceneGraph graph, bool preserveInstances)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ObjectDisposedException.ThrowIf(_disposed, this);

        ExecutionPlan plan = _compiler.Compile(graph);
        NodeRuntime[] previous = _runtimes;
        bool[]? reused = preserveInstances && previous.Length > 0 ? new bool[previous.Length] : null;
        NodeRuntime[] runtimes = BuildRuntimes(plan, graph, previous, reused);

        DisposeRuntimes(previous, reused, _compiler.Host);

        _runtimes = runtimes;
        _slots = new GpuTextureRef[plan.SlotCount];
        _rentedSlots = new GpuTextureRef[plan.SlotCount];
        _aliasSafe = ComputeAliasSafety(plan, runtimes);
        _sourceTextures = new GpuTextureRef[plan.Steps.Count];
        _rentSlot = PlanRentedSlots(plan);
        _stepGenerates = new bool[plan.Steps.Count];
        for (int i = 0; i < plan.Steps.Count; i++)
        {
            PlanStep step = plan.Steps[i];
            _stepGenerates[i] = step.Kind == NodeKind.Effect
                && _compiler.Registry.TryGet(step.EffectId, out IEffect effect)
                && effect.Category == EffectCategory.Generator;
        }

        _stepHasPicture = new bool[plan.Steps.Count];
        // Force EnsureInitialized to check per-runtime dimensions so new instances initialize on next frame
        // while already-initialized surviving instances skip redundant Initialize calls at unchanged resolution.
        _initializedWidth = 0;
        _initializedHeight = 0;
        BindRequirements(plan);
        Volatile.Write(ref _plan, plan);
    }

    /// <summary>
    /// [Command] Mutates parameter overrides and bypass flags in place when the topology matches the active plan,
    /// avoiding per-frame shader/instance recreation during slider drags and MIDI sweeps (spec §15.3).
    /// </summary>
    public bool ApplyNodeEdits(SceneGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (_disposed)
            return false;

        ExecutionPlan plan = Volatile.Read(ref _plan);
        if (plan.GraphNodeCount != graph.Nodes.Count || _runtimes.Length != plan.Steps.Count)
            return false;

        for (int step = 0; step < plan.Steps.Count; step++)
        {
            PlanStep s = plan.Steps[step];
            if ((uint)s.NodeIndex >= (uint)graph.Nodes.Count)
                return false;
            SceneNode node = graph.Nodes[s.NodeIndex];
            if (!string.Equals(node.InstanceId, s.InstanceId, StringComparison.Ordinal)
                || node.Kind != s.Kind
                || !string.Equals(node.EffectId, s.EffectId, StringComparison.Ordinal))
            {
                return false;
            }
        }

        for (int step = 0; step < plan.Steps.Count; step++)
        {
            SceneNode node = graph.Nodes[plan.Steps[step].NodeIndex];
            NodeRuntime runtime = _runtimes[step];
            bool gradientsChanged = !ReferenceEquals(runtime.Gradients, node.Gradients);
            bool customChanged = !ReferenceEquals(runtime.Custom, node.Custom);
            bool nodeChanged = !ReferenceEquals(runtime.Params, node.Params)
                || gradientsChanged
                || customChanged
                || plan.Steps[step].Enabled != node.Enabled;
            runtime.Params = node.Params;
            if (gradientsChanged)
            {
                runtime.Gradients = node.Gradients;
                runtime.Instance?.SetGradients(runtime.Gradients);
            }
            if (customChanged)
                PushCustom(runtime, node.Custom);
            runtime.AssetSourceKey = runtime.HasAssetParam
                ? AssetPathKey.ResolveSourceKey(_deckTag, node)
                : null;
            if (runtime.Faulted && nodeChanged)
            {
                runtime.Faulted = false;
                runtime.InitializedWidth = 0;
                runtime.InitializedHeight = 0;
                _initializedWidth = 0;
                _initializedHeight = 0;
            }
            plan.SetStepEnabled(step, node.Enabled);
        }

        BindRequirements(plan);
        return true;
    }

    /// <summary>
    /// [Command] Renders one frame and returns the texture that holds the graph output (an invalid ref when the
    /// scene is empty or has no usable source yet — the shell then presents black).
    /// </summary>
    public GpuTextureRef Execute(in FrameContext ctx, IRenderContext render, ISourceFrameProvider sources,
        int targetWidth = 0, int targetHeight = 0, GpuTextureRef outputOverride = default)
    {
        ArgumentNullException.ThrowIfNull(render);
        ArgumentNullException.ThrowIfNull(sources);

        ExecutionPlan plan = Volatile.Read(ref _plan);
        if (_disposed || plan.Steps.Count == 0)
            return default;

        ResolveSources(plan, sources);
        if (!ResolveFrameSize(plan, targetWidth, targetHeight))
            return default; // no frame size known yet: nothing to rent, nothing to draw, no throw

        EnsureInitialized();

        // A valid override aliases the terminal slot to the caller's target for the whole frame:
        // intermediate writers reusing that slot draw into the target (overwritten by the terminal
        // step last), so the composited result lands in the target without a final copy.
        int overrideSlot = outputOverride.IsValid ? plan.TerminalSlot : -1;
        for (int slot = 0; slot < _slots.Length; slot++)
        {
            if (slot == overrideSlot)
            {
                _slots[slot] = outputOverride;
                _rentedSlots[slot] = outputOverride;
                continue;
            }

            _slots[slot] = _rentSlot[slot] ? render.RentTempTexture(_frameWidth, _frameHeight) : default;
            _rentedSlots[slot] = _slots[slot];
        }

        Span<GpuTextureRef> mergeInputs = stackalloc GpuTextureRef[SceneGraph.MergePortCount];

        for (int step = 0; step < plan.Steps.Count; step++)
        {
            PlanStep current = plan.Steps[step];
            bool anyInputPicture = AnyInputPicture(current);
            switch (current.Kind)
            {
                case NodeKind.Source:
                    // Zero copy: the capture texture already lives on the GPU, the slot just aliases it.
                    _slots[current.OutputSlot] = _sourceTextures[step];
                    _stepHasPicture[step] = _sourceTextures[step].IsValid;
                    break;
                case NodeKind.Effect:
                    ExecuteEffect(plan, current, step, ctx, render, sources, anyInputPicture);
                    break;
                case NodeKind.Merge:
                    if (anyInputPicture)
                    {
                        ExecuteMerge(plan, current, step, ctx, render, mergeInputs);
                        _stepHasPicture[step] = true;
                    }
                    else
                    {
                        // Nothing upstream has a picture: clear the rented slot so stale pixels never present.
                        _stepHasPicture[step] = false;
                        ClearStepOutput(current, render);
                    }
                    break;
                case NodeKind.Output:
                case NodeKind.ControlSource:
                case NodeKind.ControlProcessor:
                    break; // output reads terminal slot; control nodes evaluate on the control plan before video passes
            }

            // Capture window for node previews: this step's slot still holds its own output here; the next
            // step may reuse and overwrite it within the same frame.
            if (StepOutputHook is { } hook
                && current.Kind is NodeKind.Source or NodeKind.Effect or NodeKind.Merge
                && (uint)current.OutputSlot < (uint)_slots.Length
                && _slots[current.OutputSlot].IsValid)
            {
                hook(current.InstanceId, _slots[current.OutputSlot]);
            }
        }

        int terminal = plan.TerminalSlot;
        return terminal >= 0 && terminal < _slots.Length ? _slots[terminal] : default;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        DisposeRuntimes(_runtimes, null, _compiler.Host);
        _runtimes = Array.Empty<NodeRuntime>();
        _plan = ExecutionPlan.Empty;
        _slots = Array.Empty<GpuTextureRef>();
        _rentedSlots = Array.Empty<GpuTextureRef>();
        _aliasSafe = Array.Empty<bool>();
        _sourceTextures = Array.Empty<GpuTextureRef>();
        _rentSlot = Array.Empty<bool>();
        _stepGenerates = Array.Empty<bool>();
        _stepHasPicture = Array.Empty<bool>();
    }

    private void ExecuteEffect(ExecutionPlan plan, in PlanStep step, int stepIndex, in FrameContext ctx,
        IRenderContext render, ISourceFrameProvider sources, bool anyPictureInput)
    {
        int portCount = Math.Clamp(step.InputSteps.Length, 1, SceneGraph.MaxVideoInputPorts);
        Span<GpuTextureRef> buffer = stackalloc GpuTextureRef[SceneGraph.MaxVideoInputPorts];
        Span<GpuTextureRef> inputs = buffer[..portCount];
        for (int port = 0; port < portCount; port++)
            inputs[port] = InputTexture(plan, step, port);

        if (_runtimes[stepIndex].HasAssetParam)
        {
            inputs[0] = _runtimes[stepIndex].AssetSourceKey is { Length: > 0 } assetKey
                && sources.TryGetSource(assetKey, out GpuTextureRef assetTexture)
                ? assetTexture
                : default;
        }

        GpuTextureRef primaryInput = inputs[0];
        GpuTextureRef output = (uint)step.OutputSlot < (uint)_rentedSlots.Length
            ? _rentedSlots[step.OutputSlot]
            : _slots[step.OutputSlot];

        NodeRuntime runtime = _runtimes[stepIndex];
        IEffectInstance? instance = runtime.Instance;
        ParamLayout? layout = runtime.Layout;
        bool primaryPicture = PrimaryInputPicture(step);
        if (instance is null || layout is null || runtime.Faulted || runtime.UsesFallback)
        {
            // Missing, faulted, or never-instantiated node degrades to passthrough so the rest of the
            // graph stays live. UsesFallback must short-circuit here: the stub instance would blit.
            Passthrough(render, primaryInput, output, in step, stepIndex);
            _stepHasPicture[stepIndex] = primaryPicture;
            return;
        }

        try
        {
            layout.Resolve(runtime.Params, in ctx, runtime.Buffer);
            ApplyCustomArgDefaults(runtime);
            Modulator?.Modulate(step.NodeIndex, layout, runtime.Buffer, in ctx);
            instance.SetParams(runtime.Buffer); // contract: once per frame, bypassed or not

            if (!step.Enabled)
            {
                // Bypass is the identity: consumers see the input unchanged. An unbound input has no texture to
                // pass through, and a freshly rented slot holds the previous frame's pixels, so it is cleared.
                runtime.HistoryProxy?.Reset();
                Passthrough(render, primaryInput, output, in step, stepIndex);
                _stepHasPicture[stepIndex] = primaryPicture;
                return;
            }

            if (!_stepGenerates[stepIndex] && !runtime.HasAssetParam && !anyPictureInput)
            {
                // No source/generator feeds this video chain: output transparent black instead of letting the
                // effect invent endless artifacts from an empty input (zero-depth rule).
                runtime.HistoryProxy?.Reset();
                ClearStepOutput(step, render);
                _stepHasPicture[stepIndex] = false;
                return;
            }

            int historyFrames = Math.Clamp(instance.HistoryFramesRequired, 0, MaxHistoryFrames);
            if (historyFrames == 0)
            {
                instance.ProcessMulti(in ctx, render, inputs, output);
                _stepHasPicture[stepIndex] = true;
                return;
            }

            NodeHistoryRenderProxy proxy = runtime.HistoryProxy ??= new NodeHistoryRenderProxy();
            bool hasLocalRing = proxy.Prepare(_compiler.Host, render, historyFrames, _frameWidth, _frameHeight);
            instance.ProcessMulti(in ctx, proxy, inputs, output);
            if (hasLocalRing)
            {
                // Recursive 1-frame feedback (trails, datamosh) feeds its own previous output back so downstream
                // nodes do not corrupt the loop; multi-frame temporal taps (slit scan, ghost) record clean input frames.
                GpuTextureRef toRecord = historyFrames == 1 ? output : primaryInput;
                proxy.Record(toRecord);
            }

            _stepHasPicture[stepIndex] = true;
        }
        catch (Exception exception)
        {
            // Isolate one broken effect node: mark faulted (logs once until edited) and pass input through.
            runtime.Faulted = true;
            runtime.HistoryProxy?.Reset();
            _compiler.Host.Log($"effect '{step.EffectId}' ({step.InstanceId}) failed at runtime, bypassing to passthrough: {exception.Message}");
            Passthrough(render, primaryInput, output, in step, stepIndex);
            _stepHasPicture[stepIndex] = primaryPicture;
        }
    }

    /// <summary>[Query] True when any input port of <paramref name="step"/> produced a picture this frame.</summary>
    private bool AnyInputPicture(in PlanStep step)
    {
        for (int port = 0; port < step.InputSteps.Length; port++)
        {
            int producer = step.InputSteps[port];
            if (producer >= 0 && (uint)producer < (uint)_stepHasPicture.Length && _stepHasPicture[producer])
                return true;
        }

        return false;
    }

    /// <summary>[Query] True when port 0 of <paramref name="step"/> produced a picture this frame.</summary>
    private bool PrimaryInputPicture(in PlanStep step)
    {
        if (step.InputSteps.Length == 0)
            return false;
        int producer = step.InputSteps[0];
        return producer >= 0 && (uint)producer < (uint)_stepHasPicture.Length && _stepHasPicture[producer];
    }

    private void ClearStepOutput(in PlanStep step, IRenderContext render)
    {
        if ((uint)step.OutputSlot >= (uint)_slots.Length)
            return;
        GpuTextureRef output = (uint)step.OutputSlot < (uint)_rentedSlots.Length && _rentedSlots[step.OutputSlot].IsValid
            ? _rentedSlots[step.OutputSlot]
            : _slots[step.OutputSlot];
        if (!output.IsValid)
            return;
        render.Clear(output);
        _slots[step.OutputSlot] = output;
    }

    /// <summary>
    /// Identity passthrough for a bypassed/faulted step: when the compile-time safety flag allows it, the
    /// step's slot simply aliases the input texture (zero copy, like source slots) and downstream readers
    /// see the input unchanged; otherwise the input is copied as before. Writers never draw through
    /// <see cref="_slots"/>, so an alias can never become an in-place-write target.
    /// </summary>
    private void Passthrough(IRenderContext render, GpuTextureRef input, GpuTextureRef rentedOutput,
        in PlanStep step, int stepIndex)
    {
        if (input.IsValid
            && (uint)stepIndex < (uint)_aliasSafe.Length && _aliasSafe[stepIndex]
            && input.SlotId != rentedOutput.SlotId
            && (uint)step.OutputSlot < (uint)_slots.Length)
        {
            _slots[step.OutputSlot] = input;
            return;
        }

        BlitOrClear(render, input, rentedOutput);
    }

    /// <summary>
    /// A passthrough alias keeps the input texture alive until the aliased step's last consumer ran. That
    /// is safe only when nobody overwrites the input's physical texture in that window: source/asset inputs
    /// are external and never written by the scheduler, and a rented input slot is safe when no later step
    /// (up to the aliased step's last consumer, or plan end for the terminal slot) writes that slot — the
    /// allocator would otherwise hand it to that writer, including a downstream consumer drawing in-place.
    /// </summary>
    private static bool[] ComputeAliasSafety(ExecutionPlan plan, NodeRuntime[] runtimes)
    {
        bool[] safe = new bool[plan.Steps.Count];
        for (int step = 0; step < plan.Steps.Count; step++)
        {
            PlanStep current = plan.Steps[step];
            if (current.Kind is not (NodeKind.Effect or NodeKind.Merge))
                continue;

            int producer = current.Kind == NodeKind.Effect
                ? (current.InputSteps.Length > 0 ? current.InputSteps[0] : -1)
                : PrimaryProducer(in current);
            if (producer < 0)
            {
                // Asset-bound effects read an external texture at runtime, never a scheduler slot.
                safe[step] = current.Kind == NodeKind.Effect
                    && step < runtimes.Length && runtimes[step].HasAssetParam;
                continue;
            }

            if (plan.Steps[producer].Kind == NodeKind.Source
                || (current.Kind == NodeKind.Effect && step < runtimes.Length && runtimes[step].HasAssetParam))
            {
                safe[step] = true;
                continue;
            }

            int inputSlot = plan.Steps[producer].OutputSlot;
            if (inputSlot < 0)
                continue;

            int lastConsumer = current.OutputSlot >= 0 && current.OutputSlot == plan.TerminalSlot
                ? plan.Steps.Count - 1
                : LastConsumerStep(plan, step);
            bool ok = true;
            for (int w = step + 1; w <= lastConsumer && ok; w++)
                ok = plan.Steps[w].OutputSlot != inputSlot;
            safe[step] = ok;
        }

        return safe;
    }

    private static int PrimaryProducer(in PlanStep step)
    {
        for (int port = 0; port < step.InputSteps.Length; port++)
        {
            if (step.InputSteps[port] >= 0)
                return step.InputSteps[port];
        }

        return -1;
    }

    private static int LastConsumerStep(ExecutionPlan plan, int producerStep)
    {
        int last = producerStep;
        for (int step = producerStep + 1; step < plan.Steps.Count; step++)
        {
            int[] inputs = plan.Steps[step].InputSteps;
            for (int port = 0; port < inputs.Length; port++)
            {
                if (inputs[port] == producerStep)
                {
                    last = step;
                    break;
                }
            }
        }

        return last;
    }

    /// <summary>Passes the input through, or clears the target when the port has no producer.</summary>
    private static void BlitOrClear(IRenderContext render, GpuTextureRef input, GpuTextureRef output)
    {
        if (input.IsValid)
            render.Blit(input, output);
        else
            render.Clear(output);
    }

    private static void PushCustom(NodeRuntime runtime, CustomNodeData? custom)
    {
        runtime.Custom = custom;
        if (runtime.Instance is null)
            return;
        if (custom is null)
        {
            runtime.Instance.SetCustom(null, null, null);
            return;
        }

        runtime.Instance.SetCustom(custom.Code, custom.InputName, custom.ArgNames());
    }

    private static void ApplyCustomArgDefaults(NodeRuntime runtime)
    {
        if (runtime.Custom is not { } custom || runtime.Layout is not { } layout)
            return;

        int count = Math.Min(custom.Args.Count, CustomNodeRules.MaxArgs);
        for (int i = 0; i < count; i++)
        {
            string slotId = CustomNodeRules.SlotIdOf(i);
            if (runtime.Params.ContainsKey(slotId))
                continue;
            int index = layout.IndexOf(slotId);
            if (index < 0)
                continue;
            ParamDescriptor descriptor = layout.Describe(index);
            float value = custom.Args[i].Default;
            if (!float.IsFinite(value))
                continue;
            runtime.Buffer[index] = ParamValue.Of(Math.Clamp(value,
                MathF.Min(descriptor.Min, descriptor.Max), MathF.Max(descriptor.Min, descriptor.Max)));
        }
    }

    private void ExecuteMerge(ExecutionPlan plan, in PlanStep step, int stepIndex, in FrameContext ctx,
        IRenderContext render, Span<GpuTextureRef> inputs)
    {
        int count = 0;
        for (int port = 0; port < step.InputSteps.Length && count < inputs.Length; port++)
        {
            int producer = step.InputSteps[port];
            if (producer < 0)
                continue;
            int slot = plan.Steps[producer].OutputSlot;
            if ((uint)slot >= (uint)_slots.Length)
                continue;
            inputs[count++] = _slots[slot];
        }

        GpuTextureRef output = (uint)step.OutputSlot < (uint)_rentedSlots.Length
            ? _rentedSlots[step.OutputSlot]
            : _slots[step.OutputSlot];
        NodeRuntime runtime = _runtimes[stepIndex];
        if (!step.Enabled || runtime.Faulted)
        {
            // A bypassed or faulted merge is the identity of its first port, mirroring an effect bypass.
            Passthrough(render, count > 0 ? inputs[0] : default, output, in step, stepIndex);
            return;
        }

        try
        {
            BlendMode blend;
            float opacity;
            bool swap;
            if (runtime.Layout is { } layout)
            {
                layout.Resolve(runtime.Params, in ctx, runtime.Buffer);
                Modulator?.Modulate(step.NodeIndex, layout, runtime.Buffer, in ctx);
                ReadMergeBuffer(layout, runtime.Buffer, out blend, out opacity, out swap);
            }
            else
            {
                ReadMergeParams(runtime.Params, out blend, out opacity, out swap);
            }

            if (count == 0)
            {
                // A half-built cable in the UI must not stall the frame, and a rented slot still holds the last
                // frame's pixels: render black rather than presenting stale garbage as the graph output.
                render.Clear(output);
                return;
            }

            render.Merge(output, inputs[..count], blend, opacity, swap);
        }
        catch (Exception exception)
        {
            runtime.Faulted = true;
            _compiler.Host.Log($"merge '{step.InstanceId}' failed at runtime, bypassing to primary input: {exception.Message}");
            Passthrough(render, count > 0 ? inputs[0] : default, output, in step, stepIndex);
        }
    }

    private static void ReadMergeBuffer(ParamLayout layout, ParamValue[] buffer,
        out BlendMode blend, out float opacity, out bool swap)
    {
        blend = BlendMode.Normal;
        opacity = 1f;
        swap = false;

        int blendIdx = layout.IndexOf("blendMode");
        if ((uint)blendIdx < (uint)buffer.Length)
            blend = (BlendMode)Math.Clamp((int)MathF.Round(buffer[blendIdx].X), 0, (int)BlendMode.AlphaOver);

        int opacityIdx = layout.IndexOf("opacity");
        if ((uint)opacityIdx < (uint)buffer.Length)
            opacity = Math.Clamp(buffer[opacityIdx].X, 0f, 1f);

        int swapIdx = layout.IndexOf("swapInputs");
        if ((uint)swapIdx < (uint)buffer.Length)
            swap = buffer[swapIdx].X >= 0.5f;
    }

    private static void ReadMergeParams(IReadOnlyDictionary<string, ParamValue>? overrides,
        out BlendMode blend, out float opacity, out bool swap)
    {
        blend = BlendMode.Normal;
        opacity = 1f;
        swap = false;
        if (overrides is null)
            return;

        if (overrides.TryGetValue("blendMode", out ParamValue stored))
            blend = (BlendMode)Math.Clamp((int)MathF.Round(stored.X), 0, (int)BlendMode.AlphaOver);
        if (overrides.TryGetValue("opacity", out ParamValue alpha))
            opacity = Math.Clamp(alpha.X, 0f, 1f);
        if (overrides.TryGetValue("swapInputs", out ParamValue swapped))
            swap = swapped.X >= 0.5f;
    }

    private GpuTextureRef InputTexture(ExecutionPlan plan, in PlanStep step, int port)
    {
        if (port >= step.InputSteps.Length)
            return default;
        int producer = step.InputSteps[port];
        if (producer < 0)
            return default;
        int slot = plan.Steps[producer].OutputSlot;
        return (uint)slot < (uint)_slots.Length ? _slots[slot] : default;
    }

    /// <summary>
    /// [Command] Publishes each source texture for this frame; a source that stopped producing keeps the last
    /// texture it delivered (camera unplugged) or stays invalid, which downstream renders as black.
    /// </summary>
    private void ResolveSources(ExecutionPlan plan, ISourceFrameProvider sources)
    {
        for (int step = 0; step < plan.Steps.Count; step++)
        {
            PlanStep current = plan.Steps[step];
            if (current.Kind != NodeKind.Source)
                continue;

            // A disabled source must not keep presenting the frame it delivered before the toggle:
            // clearing the alias makes the branch render black instead of freezing the last capture.
            if (!current.Enabled)
            {
                _sourceTextures[step] = default;
                continue;
            }

            // A source that stopped producing is a different case: an unplugged camera keeps the last texture
            // it delivered (degrade, never fail) instead of blacking the show out.
            if (sources.TryGetSource(current.EffectId, out GpuTextureRef texture) && texture.IsValid)
                _sourceTextures[step] = texture;
        }
    }

    /// <summary>[Query] Frame size for this frame, taken from the target (for half-res degrade) or first usable source.</summary>
    private bool ResolveFrameSize(ExecutionPlan plan, int targetWidth, int targetHeight)
    {
        if (targetWidth > 0 && targetHeight > 0)
        {
            _frameWidth = targetWidth;
            _frameHeight = targetHeight;
            return true;
        }

        for (int step = 0; step < plan.Steps.Count; step++)
        {
            GpuTextureRef texture = _sourceTextures[step];
            if (!texture.IsValid)
                continue;
            _frameWidth = texture.Width;
            _frameHeight = texture.Height;
            break;
        }

        // A generator-only scene has no source to measure: it keeps the size of the last frame that had one,
        // and a scene that never had a source renders at the 720p default instead of never rendering at all.
        if (_frameWidth <= 0 || _frameHeight <= 0)
        {
            _frameWidth = DefaultFrameWidth;
            _frameHeight = DefaultFrameHeight;
        }

        return true;
    }

    private void EnsureInitialized()
    {
        if (_initializedWidth == _frameWidth && _initializedHeight == _frameHeight)
            return;

        // FrameContext carries no colour metadata; the shell refines it in a later slice. MVP effects only
        // need the size, and a stale-size instance would sample the wrong dimensions.
        FrameInfo frame = new(_frameWidth, _frameHeight, 0d, ColorMatrix.Bt709, ColorRange.Full);
        ExecutionPlan plan = Volatile.Read(ref _plan);
        for (int step = 0; step < _runtimes.Length; step++)
        {
            NodeRuntime runtime = _runtimes[step];
            if (runtime.Faulted || runtime.Instance is not { } instance)
                continue;
            if (runtime.InitializedWidth == _frameWidth && runtime.InitializedHeight == _frameHeight)
                continue;

            try
            {
                instance.Initialize(in frame);
                runtime.InitializedWidth = _frameWidth;
                runtime.InitializedHeight = _frameHeight;
            }
            catch (Exception exception)
            {
                runtime.Faulted = true;
                string id = step < plan.Steps.Count ? plan.Steps[step].EffectId : "unknown";
                _compiler.Host.Log($"effect '{id}' failed to initialize, bypassing to passthrough: {exception.Message}");
            }
        }

        _initializedWidth = _frameWidth;
        _initializedHeight = _frameHeight;
    }

    private NodeRuntime[] BuildRuntimes(ExecutionPlan plan, SceneGraph graph, NodeRuntime[] previous, bool[]? reused)
    {
        Dictionary<string, int>? reusableByInstanceId = null;
        if (reused is not null)
        {
            reusableByInstanceId = new Dictionary<string, int>(previous.Length, StringComparer.Ordinal);
            for (int i = 0; i < previous.Length; i++)
            {
                NodeRuntime candidate = previous[i];
                if (!candidate.Faulted && !candidate.UsesFallback && candidate.Instance is not null
                    && !string.IsNullOrEmpty(candidate.InstanceId))
                {
                    reusableByInstanceId.TryAdd(candidate.InstanceId, i);
                }
            }
        }

        NodeRuntime[] runtimes = new NodeRuntime[plan.Steps.Count];
        for (int step = 0; step < runtimes.Length; step++)
        {
            PlanStep current = plan.Steps[step];
            SceneNode node = graph.Nodes[current.NodeIndex];
            NodeRuntime runtime = new()
            {
                InstanceId = current.InstanceId,
                EffectId = current.EffectId,
                Params = node.Params,
                Gradients = node.Gradients,
                Assets = node.Assets,
            };
            if (current.Kind == NodeKind.Effect && _compiler.Registry.TryGet(current.EffectId, out IEffect effect))
            {
                if (reusableByInstanceId is not null
                    && reusableByInstanceId.TryGetValue(current.InstanceId, out int oldStep)
                    && !reused![oldStep]
                    && string.Equals(previous[oldStep].EffectId, current.EffectId, StringComparison.Ordinal)
                    && AssetsEqual(previous[oldStep].Assets, node.Assets))
                {
                    NodeRuntime surviving = previous[oldStep];
                    reused[oldStep] = true;
                    runtime.Instance = surviving.Instance;
                    runtime.HistoryProxy = surviving.HistoryProxy;
                    runtime.InitializedWidth = surviving.InitializedWidth;
                    runtime.InitializedHeight = surviving.InitializedHeight;
                    if (!ReferenceEquals(surviving.Gradients, node.Gradients))
                        runtime.Instance!.SetGradients(runtime.Gradients);
                    runtime.Custom = surviving.Custom;
                    if (!ReferenceEquals(surviving.Custom, node.Custom))
                        PushCustom(runtime, node.Custom);
                }
                else
                {
                    try
                    {
                        runtime.Instance = effect.Create(_compiler.Host);
                        runtime.Instance.SetGradients(runtime.Gradients);
                        PushCustom(runtime, node.Custom);
                    }
                    catch (Exception exception)
                    {
                        // One broken node must not reject the whole bank: degrade this node to a blit.
                        _compiler.Host.Log($"effect '{effect.Id}' failed to instantiate, using passthrough: {exception.Message}");
                        runtime.Instance = new PassthroughEffectInstance();
                        runtime.UsesFallback = true;
                    }
                }
                runtime.Layout = new ParamLayout(effect.Params);
                runtime.Buffer = runtime.Layout.CreateBuffer();
                for (int i = 0; i < effect.Params.Count; i++)
                {
                    if (effect.Params[i].Type == ParamType.Texture)
                    {
                        runtime.HasAssetParam = true;
                        break;
                    }
                }
                if (runtime.HasAssetParam)
                    runtime.AssetSourceKey = AssetPathKey.ResolveSourceKey(_deckTag, node);
            }
            else if (current.Kind == NodeKind.Merge && _compiler.Registry.TryGet(current.EffectId, out IEffect mergeEffect))
            {
                runtime.Layout = new ParamLayout(mergeEffect.Params);
                runtime.Buffer = runtime.Layout.CreateBuffer();
            }

            runtimes[step] = runtime;
        }

        return runtimes;
    }

    private static bool AssetsEqual(IReadOnlyDictionary<string, string>? left, IReadOnlyDictionary<string, string>? right)
    {
        int leftCount = left?.Count ?? 0;
        int rightCount = right?.Count ?? 0;
        if (leftCount != rightCount)
            return false;
        if (leftCount == 0)
            return true;

        foreach (KeyValuePair<string, string> pair in left!)
        {
            if (!right!.TryGetValue(pair.Key, out string? other)
                || !string.Equals(pair.Value, other, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// A slot owned only by source steps is never rented: those steps alias the capture texture into it
    /// (zero copy). Every other slot is a real render target and comes from the pool each frame.
    /// </summary>
    private static bool[] PlanRentedSlots(ExecutionPlan plan)
    {
        bool[] rented = new bool[plan.SlotCount];
        for (int step = 0; step < plan.Steps.Count; step++)
        {
            PlanStep current = plan.Steps[step];
            if (current.OutputSlot >= 0 && current.Kind != NodeKind.Source)
                rented[current.OutputSlot] = true;
        }

        return rented;
    }

    private void BindRequirements(ExecutionPlan plan)
    {
        bool requiresMask = false;
        int historyFrames = 0;
        for (int step = 0; step < plan.Steps.Count; step++)
        {
            IEffectInstance? instance = _runtimes[step].Instance;
            if (instance is null)
                continue;

            int required = Math.Clamp(instance.HistoryFramesRequired, 0, MaxHistoryFrames);
            plan.BindStepRequirements(step, instance.RequiresPersonMask, required);
            if (!plan.Steps[step].Enabled)
                continue; // a bypassed node costs no mask pass and no ring read

            requiresMask |= instance.RequiresPersonMask;
            if (required > historyFrames)
                historyFrames = required;
        }

        plan.BindRequirements(requiresMask, historyFrames);
    }

    private static void DisposeRuntimes(NodeRuntime[] runtimes, bool[]? reused, IEffectHost host)
    {
        for (int step = 0; step < runtimes.Length; step++)
        {
            if (reused is not null && reused[step])
                continue;
            runtimes[step].Instance?.Dispose();
            runtimes[step].HistoryProxy?.Dispose(host);
        }
    }

    /// <summary>
    /// Zero-alloc per-node render proxy isolating local feedback/tap rings from downstream nodes while falling back
    /// seamlessly to the deck ring when the host does not back persistent textures (e.g., headless stub hosts).
    /// </summary>
    private sealed class NodeHistoryRenderProxy : IRenderContext
    {
        private IRenderContext? _inner;
        private GpuTextureRef[] _slots = Array.Empty<GpuTextureRef>();
        private int _capacity;
        private int _width;
        private int _height;
        private int _head;
        private int _count;
        private bool _fallbackOnly;
        private bool _localActive;

        public bool Prepare(IEffectHost host, IRenderContext inner, int requiredFrames, int width, int height)
        {
            _inner = inner;
            if (width <= 0 || height <= 0 || _fallbackOnly)
            {
                _localActive = false;
                return false;
            }

            if (_capacity == requiredFrames && _width == width && _height == height && _slots.Length == requiredFrames)
            {
                _localActive = true;
                return true;
            }

            ReleaseTextures(host);
            GpuTextureRef[] created = new GpuTextureRef[requiredFrames];
            for (int i = 0; i < requiredFrames; i++)
            {
                GpuTextureRef tex = host.CreateTexture(width, height, TexturePixelFormat.Rgba8);
                if (!tex.IsValid)
                {
                    for (int j = 0; j < i; j++)
                        host.ReleaseTexture(created[j]);
                    _fallbackOnly = true;
                    _localActive = false;
                    return false;
                }
                created[i] = tex;
            }

            _slots = created;
            _capacity = requiredFrames;
            _width = width;
            _height = height;
            _head = 0;
            _count = 0;
            _localActive = true;
            return true;
        }

        public void Record(GpuTextureRef source)
        {
            if (!_localActive || _inner is null || !source.IsValid || _capacity <= 0 || _slots.Length != _capacity)
                return;

            GpuTextureRef target = _slots[_head];
            _inner.Blit(source, target);
            _head = _head + 1 == _capacity ? 0 : _head + 1;
            if (_count < _capacity)
                _count++;
        }

        public void Reset()
        {
            _head = 0;
            _count = 0;
        }

        public void Dispose(IEffectHost host)
        {
            ReleaseTextures(host);
            _fallbackOnly = false;
            _localActive = false;
            _inner = null;
        }

        private void ReleaseTextures(IEffectHost host)
        {
            for (int i = 0; i < _slots.Length; i++)
            {
                if (_slots[i].IsValid)
                    host.ReleaseTexture(_slots[i]);
            }

            _slots = Array.Empty<GpuTextureRef>();
            _capacity = 0;
            _width = 0;
            _height = 0;
            _head = 0;
            _count = 0;
        }

        public GpuTextureRef GetHistoryFrame(int framesAgo)
        {
            if (framesAgo <= 0 || !_localActive)
                return _inner!.GetHistoryFrame(framesAgo);
            if (framesAgo > _count)
                return default;

            int back = _head - framesAgo;
            int index = back >= 0 ? back : back + _capacity;
            return _slots[index];
        }

        public GpuTextureRef GetMaskTexture() => _inner!.GetMaskTexture();

        public GpuTextureRef RentTempTexture(int width, int height, TexturePixelFormat format = TexturePixelFormat.Rgba8)
            => _inner!.RentTempTexture(width, height, format);

        public void DrawShader(ICompiledShader shader, GpuTextureRef target, ReadOnlySpan<byte> uniformBlock)
            => _inner!.DrawShader(shader, target, uniformBlock);

        public void DrawPass(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination,
            ReadOnlySpan<byte> uniformBlock)
            => _inner!.DrawPass(shader, source, destination, uniformBlock);

        public void DrawPass2(ICompiledShader shader, GpuTextureRef source, GpuTextureRef history,
            GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
            => _inner!.DrawPass2(shader, source, history, destination, uniformBlock);

        public void DrawPassHistory(ICompiledShader shader, GpuTextureRef source, ReadOnlySpan<GpuTextureRef> history,
            GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
            => _inner!.DrawPassHistory(shader, source, history, destination, uniformBlock);

        public void DrawPassMulti(ICompiledShader shader, ReadOnlySpan<GpuTextureRef> sources,
            ReadOnlySpan<PortFallbackKind> fallbacks, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
            => _inner!.DrawPassMulti(shader, sources, fallbacks, destination, uniformBlock);

        public void Blit(GpuTextureRef source, GpuTextureRef target, BlendMode blend = BlendMode.Normal)
            => _inner!.Blit(source, target, blend);

        public void Clear(GpuTextureRef target) => _inner!.Clear(target);

        public void Merge(GpuTextureRef target, ReadOnlySpan<GpuTextureRef> inputs, BlendMode blend, float opacity,
            bool swapInputs)
            => _inner!.Merge(target, inputs, blend, opacity, swapInputs);
    }

    /// <summary>Fallback for one broken effect: copies its input to its output so the bank keeps rendering.</summary>
    private sealed class PassthroughEffectInstance : IEffectInstance
    {
        public int HistoryFramesRequired => 0;

        public bool RequiresPersonMask => false;

        public void SetParams(ReadOnlySpan<ParamValue> values) { }

        public void Initialize(in FrameInfo frame) { }

        public void Process(in FrameContext ctx, IRenderContext render, GpuTextureRef src, GpuTextureRef dst)
            => BlitOrClear(render, src, dst);

        public void Dispose() { }
    }

    /// <summary>Per-step state the plan does not carry: the live instance, its packed layout and the node's overrides.</summary>
    private sealed class NodeRuntime
    {
        public string InstanceId = string.Empty;
        public string EffectId = string.Empty;
        public IEffectInstance? Instance;
        public NodeHistoryRenderProxy? HistoryProxy;
        public ParamLayout? Layout;
        public ParamValue[] Buffer = Array.Empty<ParamValue>();
        public IReadOnlyDictionary<string, ParamValue> Params = SceneNode.EmptyParams;
        public IReadOnlyDictionary<string, GradientValue>? Gradients;
        public IReadOnlyDictionary<string, string>? Assets;
        public CustomNodeData? Custom;
        public int InitializedWidth;
        public int InitializedHeight;
        public bool UsesFallback;
        public bool HasAssetParam;
        public string? AssetSourceKey;
        public bool Faulted;
    }
}
