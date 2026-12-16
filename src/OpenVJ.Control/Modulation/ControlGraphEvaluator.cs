using OpenVJ.Control.Transport;
using OpenVJ.Core.Modulation;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Control.Modulation;

/// <summary>
/// Precompiled, zero-allocation evaluator for modular control nodes and <see cref="ControlEdge"/>s (TZ §5).
/// <para>
/// Compilation runs once between frames in <see cref="Compile"/> and allocates all topological steps, signal slots,
/// incoming port/param edges, and CSR-bucketed video parameter targets up front. On the render thread
/// <see cref="Evaluate"/> walks flat arrays with zero heap allocations, zero LINQ, and zero dictionary lookups.
/// </para>
/// </summary>
public sealed class ControlGraphEvaluator
{
    private const double MaxCycleCount = 1e15;

    private readonly ITransportClock _clock;
    private readonly string _deckTag;
    private CompiledControlPlan _plan = CompiledControlPlan.Empty;
    private IModulationInput? _input;

    private long _lastFrameIndex = -1;
    private double _lastTimeSeconds = -1.0;
    private BeatState _beat;

    // Live UI telemetry: written atomically per frame into preallocated array and read lazily by UI metrics snapshots.
    private float[] _primaryOutputs = Array.Empty<float>();

    public ControlGraphEvaluator(ITransportClock clock, string deckTag = "A")
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _deckTag = string.IsNullOrEmpty(deckTag) ? "A" : deckTag;
    }

    /// <summary>[Command] Shared audio/MIDI probe read once per frame.</summary>
    public IModulationInput? Input
    {
        get => Volatile.Read(ref _input);
        set => Volatile.Write(ref _input, value);
    }

    /// <summary>[Query] True when the compiled scene contains at least one control node.</summary>
    public bool HasControlNodes => Volatile.Read(ref _plan).Steps.Length > 0;

    /// <summary>
    /// [Command] Compiles the control subgraph of <paramref name="graph"/> between frames. Invalid control edges or
    /// missing targets are dropped safely so the frame path never throws.
    /// </summary>
    public void Compile(SceneGraph graph, IReadOnlyList<IEffect> catalog)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(catalog);

        CompiledControlPlan compiled = CompiledControlPlan.Build(graph, catalog, _deckTag);
        Volatile.Write(ref _plan, compiled);
        Volatile.Write(ref _primaryOutputs, new float[compiled.Steps.Length]);
        _lastFrameIndex = -1;
        _lastTimeSeconds = -1.0;
    }

    /// <summary>
    /// [Command] Updates node parameter overrides and bypass flags in place when topology matches the compiled plan,
    /// preserving live oscillator phases and envelope followers during UI slider drags or MIDI sweeps.
    /// </summary>
    public bool UpdateNodeParams(SceneGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);

        CompiledControlPlan plan = Volatile.Read(ref _plan);
        if (plan.Steps.Length == 0)
            return true;

        for (int s = 0; s < plan.Steps.Length; s++)
        {
            ref StepState step = ref plan.Steps[s];
            if ((uint)step.NodeIndex >= (uint)graph.Nodes.Count)
                return false;

            SceneNode node = graph.Nodes[step.NodeIndex];
            if (!string.Equals(node.InstanceId, step.InstanceId, StringComparison.Ordinal)
                || !string.Equals(node.EffectId, step.EffectId, StringComparison.Ordinal))
            {
                return false;
            }

            string? targetAsset = node.AssetOf(AudioStreamKey.TargetAssetKey) ?? node.AssetOf(AssetPathKey.PathParamId);
            if (!string.Equals(targetAsset, step.AudioTargetAsset, StringComparison.Ordinal))
                return false;
            if (!ReferenceEquals(node.Custom, step.CustomData))
                return false; // body/metadata change needs a plan recompile to rebuild the AST

            step.Enabled = node.Enabled;
            step.ParamLayout.Resolve(node.Params, default, step.BaseParamBuffer);
            ApplyRawValueParam(node, step.ParamLayout, step.BaseParamBuffer);
            ApplyCustomArgDefaults(node, step.CustomData, step.ParamLayout, step.BaseParamBuffer);

            // Recompute stream keys in topological order so changing sourceMode via SetParam updates downstream consumers.
            RefreshStreamKey(plan, ref step, node);
        }

        return true;
    }

    private void RefreshStreamKey(CompiledControlPlan plan, ref StepState step, SceneNode node)
    {
        if (step.Op is not (ControlNodeOp.AudioIn or ControlNodeOp.AudioExtract
            or ControlNodeOp.AudioReact or ControlNodeOp.BeatReact))
        {
            return;
        }

        float sourceModeValue = SourceModeValue(step.Op, step.BaseParamBuffer);
        AudioSourceMode mode = AudioStreamKey.ResolveMode(node, sourceModeValue);
        bool inherit = step.Op switch
        {
            ControlNodeOp.AudioIn => false,
            ControlNodeOp.AudioExtract => mode == AudioSourceMode.FromNode,
            // A wired spectrum cable always wins over the stored sourceMode for AudioReact/BeatReact.
            ControlNodeOp.AudioReact or ControlNodeOp.BeatReact =>
                step.SpectrumSourceStep >= 0 || mode == AudioSourceMode.FromNode,
            _ => false,
        };
        step.StreamKey = inherit
            ? (step.SpectrumSourceStep >= 0 ? plan.Steps[step.SpectrumSourceStep].StreamKey : string.Empty)
            : AudioStreamKey.ResolveOwnStreamKey(_deckTag, node, sourceModeValue);
    }

    private static float SourceModeValue(ControlNodeOp op, ParamValue[] buffer)
    {
        if (op == ControlNodeOp.AudioReact)
            return buffer.Length > 4 ? buffer[4].X : 0f;
        return buffer.Length > 0 ? buffer[0].X : 0f;
    }

    /// <summary>
    /// [Command] Evaluates all control nodes once for <paramref name="ctx"/> (cached by frame index) and applies all
    /// matching <see cref="ControlEdge"/> offsets onto <paramref name="values"/> of video node <paramref name="nodeIndex"/>.
    /// </summary>
    public void ModulateVideoNode(int nodeIndex, ParamLayout layout, Span<ParamValue> values, in FrameContext ctx)
    {
        CompiledControlPlan plan = Volatile.Read(ref _plan);
        if ((uint)nodeIndex >= (uint)(plan.VideoStart.Length - 1))
            return;

        int begin = plan.VideoStart[nodeIndex];
        int end = plan.VideoStart[nodeIndex + 1];
        if (begin == end)
            return;

        EvaluatePlan(plan, in ctx);

        for (int i = begin; i < end; i++)
        {
            VideoEdgeTarget edge = plan.VideoTargets[i];
            if ((uint)edge.SourceSlot >= (uint)plan.SlotValid.Length || !plan.SlotValid[edge.SourceSlot])
                continue;
            if ((uint)edge.ParamIndex >= (uint)layout.Count || edge.ParamIndex >= values.Length)
                continue;

            float raw = plan.SlotValues[edge.SourceSlot];
            if (!float.IsFinite(raw))
                continue; // raw non-finite constants are only for Is NaN / Is Infinite, never a parameter value
            float windowed = ModMap.Window(raw, edge.RangeMin, edge.RangeMax);
            float shaped = ModMap.Apply(edge.Curve, windowed);
            if (edge.Invert)
                shaped = 1f - shaped;
            float delta = ModMap.Signed(shaped, edge.Bipolar) * edge.Scale
                + edge.OffsetScale;
            values[edge.ParamIndex] = layout.ClampTo(edge.ParamIndex,
                AddOffset(values[edge.ParamIndex], edge.Component, delta));
        }
    }

    /// <summary>
    /// [Command] Evaluates the control subgraph even if no video node consumes it this frame (for UI live meters
    /// and headless testing).
    /// </summary>
    public void Evaluate(in FrameContext ctx)
    {
        CompiledControlPlan plan = Volatile.Read(ref _plan);
        if (plan.Steps.Length == 0)
            return;

        EvaluatePlan(plan, in ctx);
    }

    /// <summary>[Query] Reads the primary output slot value of a control node for UI live meters.</summary>
    /// <summary>
    /// [Query] Compile-time error of a control node (custom expression parse error), or false when it has none.
    /// </summary>
    public bool TryGetNodeError(string instanceId, out string? error)
    {
        CompiledControlPlan plan = Volatile.Read(ref _plan);
        for (int i = 0; i < plan.Steps.Length; i++)
        {
            if (string.Equals(plan.Steps[i].InstanceId, instanceId, StringComparison.Ordinal))
            {
                error = plan.Steps[i].CustomError;
                return !string.IsNullOrEmpty(error);
            }
        }

        error = null;
        return false;
    }

    public bool TryGetPrimaryOutput(string instanceId, out float value)
    {
        CompiledControlPlan plan = Volatile.Read(ref _plan);
        float[] outputs = Volatile.Read(ref _primaryOutputs);
        for (int i = 0; i < plan.Steps.Length; i++)
        {
            if (string.Equals(plan.Steps[i].InstanceId, instanceId, StringComparison.Ordinal))
            {
                value = (uint)i < (uint)outputs.Length ? outputs[i] : 0f;
                return true;
            }
        }

        value = 0f;
        return false;
    }

    /// <summary>
    /// [Query] Copies primary outputs for all control nodes into <paramref name="destination"/> (keyed by
    /// <see cref="SceneNode.InstanceId"/>) for UI metrics snapshots. Runs off the hot loop (every ~50 ms).
    /// </summary>
    public void SnapshotPrimaryOutputs(Dictionary<string, float> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        destination.Clear();

        CompiledControlPlan plan = Volatile.Read(ref _plan);
        float[] outputs = Volatile.Read(ref _primaryOutputs);
        int count = Math.Min(plan.Steps.Length, outputs.Length);
        for (int i = 0; i < count; i++)
            destination[plan.Steps[i].InstanceId] = Volatile.Read(ref outputs[i]);
    }

    /// <summary>
    /// [Query] Copies every output port of every control node into <paramref name="destination"/> keyed
    /// <c>instanceId/portId</c>. The inspector routes read the port they were wired to (for example
    /// <c>audio_react/envelope</c>), so a primary-output snapshot is not enough. Runs off the hot loop.
    /// </summary>
    public void SnapshotPortOutputs(Dictionary<string, float> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        destination.Clear();

        CompiledControlPlan plan = Volatile.Read(ref _plan);
        for (int s = 0; s < plan.Steps.Length; s++)
        {
            ref StepState step = ref plan.Steps[s];
            int count = Math.Min(step.OutputCount, step.OutputPortKeys.Length);
            for (int port = 0; port < count; port++)
            {
                int slot = step.OutputStart + port;
                if ((uint)slot >= (uint)plan.SlotValues.Length || !plan.SlotValid[slot])
                    continue;

                float value = Volatile.Read(ref plan.SlotValues[slot]);
                destination[step.OutputPortKeys[port]] = float.IsFinite(value) ? value : 0f;
            }
        }
    }

    private void EvaluatePlan(CompiledControlPlan plan, in FrameContext ctx)
    {
        if (ctx.FrameIndex == _lastFrameIndex)
            return;

        float dt = _lastTimeSeconds >= 0.0 && ctx.TimeSeconds > _lastTimeSeconds
            ? Math.Clamp((float)(ctx.TimeSeconds - _lastTimeSeconds), 0.0001f, 0.25f)
            : (1f / 60f);

        _lastFrameIndex = ctx.FrameIndex;
        _lastTimeSeconds = ctx.TimeSeconds;
        _beat = _clock.CurrentBeat;
        IModulationInput? input = Input;
        float[] telemetry = Volatile.Read(ref _primaryOutputs);

        for (int s = 0; s < plan.Steps.Length; s++)
        {
            ref StepState step = ref plan.Steps[s];
            EvaluateStep(plan, ref step, in ctx, dt, input);
            if ((uint)s < (uint)telemetry.Length && step.OutputCount > 0)
            {
                // AudioIn/AudioExtract/AudioFile/SourceAudio put spectrum gain marker at slot 0 and smoothed level at slot 1;
                // BeatReact puts collapsing pulse at slot 1 instead of the one-frame beat trigger at slot 0.
                int slotOffset = step.Op is ControlNodeOp.AudioIn or ControlNodeOp.AudioExtract
                    or ControlNodeOp.AudioFile or ControlNodeOp.SourceAudio or ControlNodeOp.BeatReact
                    && step.OutputCount > 1
                    ? 1
                    : 0;
                int primarySlot = step.OutputStart + slotOffset;
                float telemetryValue = plan.SlotValid[primarySlot] ? plan.SlotValues[primarySlot] : 0f;
                Volatile.Write(ref telemetry[s], float.IsFinite(telemetryValue) ? telemetryValue : 0f);
            }
        }
    }

    private void EvaluateStep(CompiledControlPlan plan, ref StepState step, in FrameContext ctx, float dt,
        IModulationInput? input)
    {
        // Copy base parameters and apply any ControlEdges targeting this control node's parameters.
        step.BaseParamBuffer.CopyTo(step.EvalParamBuffer, 0);
        for (int i = 0; i < step.ParamModCount; i++)
        {
            ControlParamEdge mod = plan.ControlParamEdges[step.ParamModStart + i];
            if ((uint)mod.SourceSlot >= (uint)plan.SlotValid.Length || !plan.SlotValid[mod.SourceSlot])
                continue;

            float raw = plan.SlotValues[mod.SourceSlot];
            if (!float.IsFinite(raw))
                continue; // same policy as video edges: non-finite raw values never move a parameter
            float windowed = ModMap.Window(raw, mod.RangeMin, mod.RangeMax);
            float shaped = ModMap.Apply(mod.Curve, windowed);
            if (mod.Invert)
                shaped = 1f - shaped;
            float delta = ModMap.Signed(shaped, mod.Bipolar) * mod.Scale + mod.OffsetScale;
            step.EvalParamBuffer[mod.ParamIndex] = step.ParamLayout.ClampTo(
                mod.ParamIndex, AddOffset(step.EvalParamBuffer[mod.ParamIndex], 0, delta));
        }

        if (!step.Enabled)
        {
            // Bypassing processors passes input 0 through (silencing extra outputs); bypassing sources mutes them.
            if (step.Op is ControlNodeOp.Math or ControlNodeOp.Mix
                or ControlNodeOp.MathAdd or ControlNodeOp.MathSub or ControlNodeOp.MathMul or ControlNodeOp.MathDiv
                or ControlNodeOp.Smooth or ControlNodeOp.Gate or ControlNodeOp.Switch or ControlNodeOp.Combine
                or ControlNodeOp.Custom or ControlNodeOp.Compare or ControlNodeOp.And or ControlNodeOp.Or
                or ControlNodeOp.Not or ControlNodeOp.Branch or ControlNodeOp.IsNaN or ControlNodeOp.IsInfinite)
            {
                bool hasIn0 = TryReadInput(plan, ref step, 0, out float passthrough);
                SetOutput(plan, ref step, 0, hasIn0 ? passthrough : 0f, hasIn0);
                for (int o = 1; o < step.OutputCount; o++)
                    SetOutput(plan, ref step, o, 0f, false);
            }
            else
            {
                for (int o = 0; o < step.OutputCount; o++)
                    SetOutput(plan, ref step, o, 0f, false);
            }
            return;
        }

        switch (step.Op)
        {
            case ControlNodeOp.SourceAudio:
                EvalAudioBands(plan, ref step, dt, input, step.StreamKey, gain: 1f, smooth: 0.25f);
                break;
            case ControlNodeOp.AudioIn:
                EvalAudioIn(plan, ref step, dt, input);
                break;
            case ControlNodeOp.AudioExtract:
                EvalAudioExtract(plan, ref step, dt, input);
                break;
            case ControlNodeOp.AudioReact:
                EvalAudioReact(plan, ref step, dt, input);
                break;
            case ControlNodeOp.AudioFile:
                EvalAudioBands(plan, ref step, dt, input, step.StreamKey, gain: 1f, smooth: 0.25f);
                break;
            case ControlNodeOp.BeatReact:
                EvalBeatReact(plan, ref step, input);
                break;
            case ControlNodeOp.Sine:
                EvalSine(plan, ref step, in ctx, dt);
                break;
            case ControlNodeOp.Random:
                EvalRandom(plan, ref step, in ctx);
                break;
            case ControlNodeOp.MidiIn:
                EvalMidiIn(plan, ref step, input);
                break;
            case ControlNodeOp.Value:
                // Raw on purpose: Is NaN / Is Infinite inspect non-finite constants that a programmatic graph can
                // store; every other node output stays sanitized to a finite value.
                WriteRawOutput(plan, ref step, 0, step.EvalParamBuffer[0].X, true);
                break;
            case ControlNodeOp.Beat:
                EvalBeat(plan, ref step);
                break;
            case ControlNodeOp.Math:
                EvalMath(plan, ref step);
                break;
            case ControlNodeOp.MathAdd:
            case ControlNodeOp.MathSub:
            case ControlNodeOp.MathMul:
            case ControlNodeOp.MathDiv:
                EvalArithmetic(plan, ref step, step.Op);
                break;
            case ControlNodeOp.Mix:
                EvalMix(plan, ref step);
                break;
            case ControlNodeOp.Smooth:
                EvalSmooth(plan, ref step, dt);
                break;
            case ControlNodeOp.Gate:
                EvalGate(plan, ref step);
                break;
            case ControlNodeOp.Switch:
                EvalSwitch(plan, ref step);
                break;
            case ControlNodeOp.Combine:
                EvalCombine(plan, ref step, dt);
                break;
            case ControlNodeOp.Custom:
                EvalCustom(plan, ref step);
                break;
            case ControlNodeOp.Compare:
                EvalCompare(plan, ref step);
                break;
            case ControlNodeOp.And:
            case ControlNodeOp.Or:
                EvalLogicBinary(plan, ref step, step.Op == ControlNodeOp.And);
                break;
            case ControlNodeOp.Not:
                EvalNot(plan, ref step);
                break;
            case ControlNodeOp.Branch:
                EvalBranch(plan, ref step);
                break;
            case ControlNodeOp.IsNaN:
                EvalIsNan(plan, ref step);
                break;
            case ControlNodeOp.IsInfinite:
                EvalIsInfinite(plan, ref step);
                break;
        }
    }

    private static void EvalCompare(CompiledControlPlan plan, ref StepState step)
    {
        bool hasA = TryReadInput(plan, ref step, 0, out float a);
        bool hasB = TryReadInput(plan, ref step, 1, out float b);
        if (!hasA)
            a = 0f;
        if (!hasB)
            b = step.EvalParamBuffer.Length > 1 ? step.EvalParamBuffer[1].X : 0f; // constB fallback

        int condition = Math.Clamp((int)MathF.Round(step.EvalParamBuffer[0].X), 0, 5);
        float result = condition switch
        {
            0 => a == b ? 1f : 0f,
            1 => a != b ? 1f : 0f,
            2 => a < b ? 1f : 0f,
            3 => a <= b ? 1f : 0f,
            4 => a > b ? 1f : 0f,
            _ => a >= b ? 1f : 0f,
        };

        SetOutput(plan, ref step, 0, result, hasA || hasB);
    }

    private static void EvalLogicBinary(CompiledControlPlan plan, ref StepState step, bool isAnd)
    {
        bool hasA = TryReadInput(plan, ref step, 0, out float a);
        bool hasB = TryReadInput(plan, ref step, 1, out float b);
        bool ta = hasA && a != 0f;
        bool tb = hasB && b != 0f;
        float result = isAnd ? (ta && tb ? 1f : 0f) : (ta || tb ? 1f : 0f);
        SetOutput(plan, ref step, 0, result, hasA || hasB);
    }

    private static void EvalNot(CompiledControlPlan plan, ref StepState step)
    {
        bool hasIn = TryReadInput(plan, ref step, 0, out float value);
        SetOutput(plan, ref step, 0, hasIn && value != 0f ? 0f : 1f, hasIn);
    }

    private static void EvalBranch(CompiledControlPlan plan, ref StepState step)
    {
        bool hasPredicate = TryReadInput(plan, ref step, 0, out float predicate);
        bool pickTrue = hasPredicate && predicate != 0f;
        bool valid = TryReadInput(plan, ref step, pickTrue ? 1 : 2, out float chosen);
        SetOutput(plan, ref step, 0, valid ? chosen : 0f, valid);
    }

    private static void EvalIsNan(CompiledControlPlan plan, ref StepState step)
    {
        bool hasIn = TryReadInput(plan, ref step, 0, out float value, allowNonFinite: true);
        SetOutput(plan, ref step, 0, hasIn && float.IsNaN(value) ? 1f : 0f, hasIn);
    }

    private static void EvalIsInfinite(CompiledControlPlan plan, ref StepState step)
    {
        bool hasIn = TryReadInput(plan, ref step, 0, out float value, allowNonFinite: true);
        SetOutput(plan, ref step, 0, hasIn && float.IsInfinity(value) ? 1f : 0f, hasIn);
    }

    /// <summary>
    /// Preserves a non-finite constant on <c>ctrl.value</c> (ParamLayout folds non-finite inputs to the minimum,
    /// which would hide NaN/Infinity from the guard nodes). Finite values keep the normal clamp path.
    /// </summary>
    private static void ApplyRawValueParam(SceneNode node, ParamLayout layout, ParamValue[] buffer)
    {
        if (!string.Equals(node.EffectId, ControlNodeCatalog.ValueId, StringComparison.Ordinal)
            || node.Params is null
            || !node.Params.TryGetValue("value", out ParamValue stored)
            || float.IsFinite(stored.X))
        {
            return;
        }

        int index = layout.IndexOf("value");
        if ((uint)index < (uint)buffer.Length)
            buffer[index] = stored;
    }

    private static void EvalCustom(CompiledControlPlan plan, ref StepState step)
    {
        CustomExpression? expression = step.CustomExpression;
        if (expression is null)
        {
            SetOutput(plan, ref step, 0, 0f, false);
            return;
        }

        bool hasInput = TryReadInput(plan, ref step, 0, out float input);
        Span<float> args = stackalloc float[CustomNodeRules.MaxArgs];
        int count = Math.Min(step.EvalParamBuffer.Length, args.Length);
        for (int i = 0; i < count; i++)
            args[i] = step.EvalParamBuffer[i].X;

        float result = expression.Evaluate(hasInput ? input : 0f, args);
        SetOutput(plan, ref step, 0, result, true);
    }

    private static void ApplyCustomArgDefaults(
        SceneNode node, CustomNodeData? custom, ParamLayout layout, ParamValue[] buffer)
    {
        if (custom is null)
            return;

        int count = Math.Min(custom.Args.Count, CustomNodeRules.MaxArgs);
        for (int i = 0; i < count; i++)
        {
            string slotId = CustomNodeRules.SlotIdOf(i);
            if (node.Params.ContainsKey(slotId))
                continue;
            int index = layout.IndexOf(slotId);
            if (index < 0)
                continue;
            ParamDescriptor descriptor = layout.Describe(index);
            float value = custom.Args[i].Default;
            if (!float.IsFinite(value))
                continue;
            buffer[index] = ParamValue.Of(Math.Clamp(value, MathF.Min(descriptor.Min, descriptor.Max),
                MathF.Max(descriptor.Min, descriptor.Max)));
        }
    }

    private static void EvalAudioIn(CompiledControlPlan plan, ref StepState step, float dt, IModulationInput? input)
    {
        float gain = step.EvalParamBuffer[1].X;
        float smooth = Math.Clamp(step.EvalParamBuffer[2].X, 0f, 0.95f);
        EvalAudioBands(plan, ref step, dt, input, step.StreamKey, gain, smooth);
    }

    private static void EvalAudioExtract(CompiledControlPlan plan, ref StepState step, float dt, IModulationInput? input)
    {
        int mode = (int)MathF.Round(step.EvalParamBuffer[0].X);
        float upstreamGain = 1f;
        if (mode == (int)AudioSourceMode.FromNode)
        {
            // Strict isolation: an unwired FromNode extractor stays silent rather than falling back to OS audio.
            if (step.InputSlots[0] < 0 || !TryReadInput(plan, ref step, 0, out upstreamGain))
            {
                SetOutput(plan, ref step, 0, 0f, false);
                SetOutput(plan, ref step, 1, 0f, false);
                return;
            }
        }

        float gain = step.EvalParamBuffer[1].X * upstreamGain;
        float smooth = Math.Clamp(step.EvalParamBuffer[2].X, 0f, 0.95f);
        EvalAudioBands(plan, ref step, dt, input, step.StreamKey, gain, smooth);
    }

    // Shared zero-alloc band aggregator for SourceAudio, ctrl.audio_in, and ctrl.audio_extract.
    private static void EvalAudioBands(
        CompiledControlPlan plan,
        ref StepState step,
        float dt,
        IModulationInput? input,
        string streamKey,
        float gain,
        float smooth)
    {
        if (input is null
            || string.IsNullOrEmpty(streamKey)
            || !input.TryGetBands(streamKey, out ReadOnlySpan<float> bands)
            || bands.Length == 0)
        {
            SetOutput(plan, ref step, 0, 0f, false); // spectrum
            SetOutput(plan, ref step, 1, 0f, false); // level
            return;
        }

        float sum = 0f;
        for (int i = 0; i < bands.Length; i++)
            sum += Unit(bands[i]);
        float raw = Math.Clamp((sum / bands.Length) * gain, 0f, 1f);

        float alpha = smooth <= 0f ? 1f : Math.Clamp(1f - MathF.Pow(smooth, dt * 60f), 0.01f, 1f);
        step.StateA += (raw - step.StateA) * alpha;

        SetOutput(plan, ref step, 0, gain, true);          // spectrum ref carries gain multiplier
        SetOutput(plan, ref step, 1, step.StateA, true);   // level
    }

    private static void EvalAudioReact(CompiledControlPlan plan, ref StepState step, float dt, IModulationInput? input)
    {
        // A wired spectrum cable always selects the input source; unwired FromNode stays silent, OS modes read own stream.
        int sourceIndex = step.EvalParamBuffer.Length > 4 ? (int)MathF.Round(step.EvalParamBuffer[4].X) : 0;
        bool fromNode = step.SpectrumSourceStep >= 0 || sourceIndex == 0;
        float upstreamGain = 1f;
        if (fromNode)
        {
            if (step.InputSlots[0] < 0
                || string.IsNullOrEmpty(step.StreamKey)
                || !TryReadInput(plan, ref step, 0, out upstreamGain))
            {
                SetAudioReactOutputs(plan, ref step, 0f, 0f, 0f, 0f, valid: false);
                return;
            }
        }
        else if (string.IsNullOrEmpty(step.StreamKey))
        {
            SetAudioReactOutputs(plan, ref step, 0f, 0f, 0f, 0f, valid: false);
            return;
        }

        if (input is null || !input.TryGetBands(step.StreamKey, out ReadOnlySpan<float> bands) || bands.Length == 0)
        {
            SetAudioReactOutputs(plan, ref step, 0f, 0f, 0f, 0f, valid: false);
            return;
        }

        int bandGroup = (int)MathF.Round(step.EvalParamBuffer[0].X);
        float threshold = Math.Clamp(step.EvalParamBuffer[1].X, 0f, 0.95f);
        float attackSec = Math.Max(0.001f, step.EvalParamBuffer[2].X * 0.001f);
        float releaseSec = Math.Max(0.005f, step.EvalParamBuffer[3].X * 0.001f);
        float gain = step.EvalParamBuffer.Length > 5 ? Math.Clamp(step.EvalParamBuffer[5].X, 0f, 4f) : 1f;
        bool useRange = step.EvalParamBuffer.Length > 8 && step.EvalParamBuffer[6].X >= 0.5f;

        float bandValue = useRange
            ? SampleBandRange(bands, step.EvalParamBuffer[7].X, step.EvalParamBuffer[8].X)
            : SampleBandGroup(bands, bandGroup);
        float raw = Math.Clamp(bandValue * upstreamGain * gain, 0f, 1f);
        float previous = step.StateB;
        step.StateB = raw;

        float gated = raw < threshold || threshold >= 1f ? 0f : (raw - threshold) / (1f - threshold);
        float tau = gated > step.StateA ? attackSec : releaseSec;
        float coeff = 1f - MathF.Exp(-dt / tau);
        step.StateA += (gated - step.StateA) * coeff;

        float trigger = raw >= threshold && previous < threshold ? 1f : 0f;
        // Hysteresis gate: latch on above threshold, release only below 85% of it to stop chatter near the edge.
        float gate;
        if (threshold >= 1f)
            gate = 0f;
        else if (raw >= threshold)
            gate = 1f;
        else
            gate = step.StateC >= 0.5f && raw >= threshold * 0.85f ? 1f : 0f;
        step.StateC = gate;

        SetAudioReactOutputs(plan, ref step, Math.Clamp(step.StateA, 0f, 1f), trigger, raw, gate, valid: true);
    }

    private static void SetAudioReactOutputs(CompiledControlPlan plan, ref StepState step,
        float envelope, float trigger, float level, float gate, bool valid)
    {
        SetOutput(plan, ref step, 0, envelope, valid);
        SetOutput(plan, ref step, 1, trigger, valid);
        SetOutput(plan, ref step, 2, level, valid);
        SetOutput(plan, ref step, 3, gate, valid);
    }

    private static void EvalBeatReact(CompiledControlPlan plan, ref StepState step, IModulationInput? input)
    {
        if (string.IsNullOrEmpty(step.StreamKey)
            || input is null
            || !input.TryGetBeat(step.StreamKey, out BeatSnapshot beat))
        {
            for (int o = 0; o < step.OutputCount; o++)
                SetOutput(plan, ref step, o, 0f, false);
            return;
        }

        float sensitivity = step.EvalParamBuffer.Length > 1 ? Math.Clamp(step.EvalParamBuffer[1].X, 0f, 1f) : 0.6f;
        bool newBeat = false;
        if (!step.HasBeatBaseline)
        {
            step.HasBeatBaseline = true;
            step.LastBeatCount = beat.BeatCount;
        }
        else if (beat.BeatCount > step.LastBeatCount)
        {
            newBeat = true;
            step.LastBeatCount = beat.BeatCount;
        }

        float minStrength = (1f - sensitivity) * 0.6f;
        bool strongEnough = beat.Strength >= minStrength;
        float pulse = strongEnough ? Unit(beat.Pulse) : 0f;
        float trigger = newBeat && strongEnough ? 1f : 0f;

        SetOutput(plan, ref step, 0, trigger, true);
        SetOutput(plan, ref step, 1, pulse, true);
        SetOutput(plan, ref step, 2, Unit(beat.Phase), true);
        SetOutput(plan, ref step, 3, Unit(beat.Tempo), true);
        SetOutput(plan, ref step, 4, Unit(beat.Confidence), true);
    }

    private void EvalSine(CompiledControlPlan plan, ref StepState step, in FrameContext ctx, float dt)
    {
        LfoShape shape = (LfoShape)Math.Clamp((int)MathF.Round(step.EvalParamBuffer[0].X), 0, (int)LfoShape.NoiseHold);
        double rateHz = step.EvalParamBuffer[1].X;
        bool tempoSynced = step.EvalParamBuffer[2].X >= 0.5f;
        double phaseOffset = step.EvalParamBuffer[3].X;
        bool bipolar = step.EvalParamBuffer[4].X >= 0.5f;

        bool hasRateMod = TryReadInput(plan, ref step, 0, out float rateMod);
        bool hasReset = TryReadInput(plan, ref step, 1, out float resetVal);
        bool resetEdge = hasReset && resetVal >= 0.5f && step.StateB < 0.5f;
        step.StateB = hasReset ? resetVal : 0f;

        double cycles;
        if (hasRateMod || hasReset || step.HasAccumulator)
        {
            if (!step.HasAccumulator)
            {
                step.HasAccumulator = true;
                step.PhaseAccumulator = (tempoSynced ? _beat.ContinuousBeats : ctx.TimeSeconds) * rateHz;
            }
            else if (resetEdge)
            {
                step.PhaseAccumulator = 0.0;
            }
            else
            {
                double effectiveRate = hasRateMod ? Math.Max(0.01, rateHz * (1.0 + rateMod)) : rateHz;
                double delta = tempoSynced ? dt * (_beat.Bpm / 60.0) * effectiveRate : dt * effectiveRate;
                step.PhaseAccumulator += delta;
            }

            cycles = step.PhaseAccumulator + phaseOffset;
        }
        else
        {
            cycles = (tempoSynced ? _beat.ContinuousBeats : ctx.TimeSeconds) * rateHz + phaseOffset;
        }

        SplitCycles(cycles, out long cycleIndex, out double fracPhase);
        double evaluated = Lfo.Evaluate(shape, fracPhase, cycleIndex);
        float output = bipolar ? (float)evaluated : (float)((evaluated + 1.0) * 0.5);
        SetOutput(plan, ref step, 0, output, true);
    }

    private void EvalRandom(CompiledControlPlan plan, ref StepState step, in FrameContext ctx)
    {
        RandomMode mode = (RandomMode)Math.Clamp((int)MathF.Round(step.EvalParamBuffer[0].X), 0, (int)RandomMode.Trigger);
        double rateHz = step.EvalParamBuffer[1].X;
        bool tempoSynced = step.EvalParamBuffer[2].X >= 0.5f;
        int seed = (int)MathF.Round(step.EvalParamBuffer[3].X);

        if (step.InputSlots[0] >= 0)
        {
            bool clockValid = TryReadInput(plan, ref step, 0, out float clockVal);
            bool rising = clockValid && clockVal >= 0.5f && step.StateB < 0.5f;
            step.StateB = clockValid ? clockVal : 0f;
            if (rising)
                step.CycleCounter++;

            float held = RandomShape.Value01(step.CycleCounter, seed);
            SetOutput(plan, ref step, 0, held, true);
            return;
        }

        double cycles = (tempoSynced ? _beat.ContinuousBeats : ctx.TimeSeconds) * rateHz;
        SplitCycles(cycles, out long cycleIndex, out double phase);
        double value = RandomShape.Evaluate(mode, phase, cycleIndex, seed);
        SetOutput(plan, ref step, 0, (float)value, true);
    }

    private static void EvalMidiIn(CompiledControlPlan plan, ref StepState step, IModulationInput? input)
    {
        if (input is null)
        {
            step.TakeoverInitialized = false;
            step.TakeoverPickedUp = false;
            SetOutput(plan, ref step, 0, 0f, false);
            SetOutput(plan, ref step, 1, 0f, false);
            return;
        }

        int channel = Math.Clamp((int)MathF.Round(step.EvalParamBuffer[0].X), 0, 15);
        int controller = Math.Clamp((int)MathF.Round(step.EvalParamBuffer[1].X), 0, 127);
        int mode = Math.Clamp((int)MathF.Round(step.EvalParamBuffer[2].X), 0, 4);

        bool hasTrigger = input.TryGetTrigger(channel, out float gate, out float velocity);
        float gateOut = hasTrigger ? Unit(gate) : 0f;

        // Other modes reuse StateA/StateB; returning to Continuous must re-anchor from the next CC.
        if (mode != 0)
        {
            step.TakeoverInitialized = false;
            step.TakeoverPickedUp = false;
        }

        switch (mode)
        {
            case 1: // NoteGate
                SetOutput(plan, ref step, 0, gateOut, hasTrigger);
                SetOutput(plan, ref step, 1, gateOut, hasTrigger);
                break;
            case 2: // NoteVelocity
                SetOutput(plan, ref step, 0, hasTrigger ? Unit(velocity) : 0f, hasTrigger);
                SetOutput(plan, ref step, 1, gateOut, hasTrigger);
                break;
            case 3: // Toggle (latches on note gate or CC >= 0.5 rising edge)
            {
                bool active = hasTrigger ? gateOut >= 0.5f : (input.TryGetController(channel, controller, out float cc) && cc >= 0.5f);
                bool seen = hasTrigger || input.TryGetController(channel, controller, out _);
                if (active && step.StateB < 0.5f)
                    step.StateA = step.StateA >= 0.5f ? 0f : 1f;
                step.StateB = active ? 1f : 0f;
                SetOutput(plan, ref step, 0, step.StateA, seen);
                SetOutput(plan, ref step, 1, gateOut, hasTrigger);
                break;
            }
            case 4: // Trigger (1-frame pulse on rising edge)
            {
                bool active = hasTrigger && gateOut >= 0.5f;
                float pulse = active && step.StateB < 0.5f ? 1f : 0f;
                step.StateB = active ? 1f : 0f;
                SetOutput(plan, ref step, 0, pulse, hasTrigger);
                SetOutput(plan, ref step, 1, pulse, hasTrigger);
                break;
            }
            default: // Continuous CC
            {
                bool hasCc = input.TryGetController(channel, controller, out float ccVal);
                float value = hasCc ? Unit(ccVal) : 0f;
                if (step.EvalParamBuffer[3].X >= 0.5f && hasCc)
                {
                    if (!step.TakeoverInitialized)
                    {
                        // First sample anchors the output; the knob has not picked it up yet.
                        step.TakeoverInitialized = true;
                        step.StateA = value;
                        step.StateB = value;
                    }
                    else if (!step.TakeoverPickedUp)
                    {
                        // Pick up when the controller crosses the held level, then follow it directly.
                        if ((step.StateB < step.StateA && value >= step.StateA)
                            || (step.StateB > step.StateA && value <= step.StateA))
                        {
                            step.TakeoverPickedUp = true;
                            step.StateA = value;
                        }
                        step.StateB = value;
                    }
                    else
                    {
                        step.StateA = value;
                        step.StateB = value;
                    }
                    value = step.StateA;
                }
                else
                {
                    step.TakeoverInitialized = false;
                    step.TakeoverPickedUp = false;
                }
                SetOutput(plan, ref step, 0, value, hasCc);
                SetOutput(plan, ref step, 1, gateOut, hasTrigger);
                break;
            }
        }
    }

    private static void EvalMath(CompiledControlPlan plan, ref StepState step)
    {
        bool hasA = TryReadInput(plan, ref step, 0, out float a);
        bool hasB = TryReadInput(plan, ref step, 1, out float b);
        if (!hasA)
            a = 0f;
        if (!hasB)
            b = step.EvalParamBuffer[5].X; // constB fallback when port B is unwired

        int op = Math.Clamp((int)MathF.Round(step.EvalParamBuffer[0].X), 0, 7);
        float inMin = step.EvalParamBuffer[1].X;
        float inMax = step.EvalParamBuffer[2].X;
        float outMin = step.EvalParamBuffer[3].X;
        float outMax = step.EvalParamBuffer[4].X;

        float result = op switch
        {
            0 => a * b,
            1 => a + b,
            2 => a - b,
            3 => MathF.Min(a, b),
            4 => MathF.Max(a, b),
            5 => Remap(a, inMin, inMax, outMin, outMax),
            6 => 1f - a,
            7 => Math.Clamp(a, MathF.Min(outMin, outMax), MathF.Max(outMin, outMax)),
            _ => a,
        };

        if (!float.IsFinite(result))
            result = 0f;

        bool valid = hasA || hasB;
        SetOutput(plan, ref step, 0, result, valid);
    }

    private static void EvalArithmetic(CompiledControlPlan plan, ref StepState step, ControlNodeOp op)
    {
        bool hasA = TryReadInput(plan, ref step, 0, out float a);
        bool hasB = TryReadInput(plan, ref step, 1, out float b);
        if (!hasA)
            a = 0f;
        if (!hasB)
            b = step.EvalParamBuffer[0].X; // constB is the only param -> index 0 (NOT [5] as in EvalMath)

        float result = op switch
        {
            ControlNodeOp.MathAdd => a + b,
            ControlNodeOp.MathSub => a - b,
            ControlNodeOp.MathMul => a * b,
            ControlNodeOp.MathDiv => b == 0f ? 0f : a / b,
            _ => 0f,
        };

        if (!float.IsFinite(result))
            result = 0f;

        SetOutput(plan, ref step, 0, result, hasA || hasB);
    }

    private static void EvalMix(CompiledControlPlan plan, ref StepState step)
    {
        int mode = Math.Clamp((int)MathF.Round(step.EvalParamBuffer[0].X), 0, 3);
        float sum = 0f;
        float product = 1f;
        float bestWeight = -1f;
        float selected = 0f;
        int count = 0;

        for (int i = 0; i < 4; i++)
        {
            if (!TryReadInput(plan, ref step, i, out float val))
                continue;

            float weight = step.EvalParamBuffer[1 + i].X;
            float weighted = val * weight;
            sum += weighted;
            product *= weighted;
            float absW = MathF.Abs(weight);
            if (absW > bestWeight)
            {
                bestWeight = absW;
                selected = weighted;
            }
            count++;
        }

        if (count == 0)
        {
            SetOutput(plan, ref step, 0, 0f, false);
            return;
        }

        float result = mode switch
        {
            1 => sum / count,
            2 => product,
            3 => selected,
            _ => sum,
        };
        SetOutput(plan, ref step, 0, float.IsFinite(result) ? result : 0f, true);
    }

    private void EvalBeat(CompiledControlPlan plan, ref StepState step)
    {
        int divIndex = Math.Clamp((int)MathF.Round(step.EvalParamBuffer[0].X), 0, 6);
        double periodBeats = divIndex switch
        {
            0 => 0.25,
            1 => 0.5,
            2 => 1.0,
            3 => 2.0,
            4 => 4.0,
            5 => 8.0,
            _ => 16.0,
        };
        double offset = step.EvalParamBuffer[1].X;

        SplitCycles((_beat.ContinuousBeats / periodBeats) + offset, out long tick, out double beatPhase);
        float pulse = 0f;
        if (!step.HasAccumulator)
        {
            step.HasAccumulator = true;
            step.CycleCounter = tick;
        }
        else if (tick != step.CycleCounter)
        {
            step.CycleCounter = tick;
            pulse = 1f;
        }

        double beatsPerBar = Math.Max(_beat.BeatsPerBar, 1);
        SplitCycles((_beat.ContinuousBeats / beatsPerBar) + offset, out _, out double barPhase);
        SetOutput(plan, ref step, 0, pulse, true);
        SetOutput(plan, ref step, 1, (float)beatPhase, true);
        SetOutput(plan, ref step, 2, (float)barPhase, true);
    }

    private static void EvalSmooth(CompiledControlPlan plan, ref StepState step, float dt)
    {
        if (!TryReadInput(plan, ref step, 0, out float target))
        {
            step.HasAccumulator = false;
            SetOutput(plan, ref step, 0, 0f, false);
            return;
        }

        float attackSec = Math.Max(0f, step.EvalParamBuffer[0].X) * 0.001f;
        float releaseSec = Math.Max(0f, step.EvalParamBuffer[1].X) * 0.001f;

        if (!step.HasAccumulator)
        {
            step.HasAccumulator = true;
            step.StateA = target;
        }
        else
        {
            float tau = target > step.StateA ? attackSec : releaseSec;
            if (tau <= 0.0005f)
            {
                step.StateA = target;
            }
            else
            {
                float alpha = 1f - MathF.Exp(-dt / tau);
                step.StateA += (target - step.StateA) * alpha;
            }
        }

        SetOutput(plan, ref step, 0, step.StateA, true);
    }

    private static void EvalGate(CompiledControlPlan plan, ref StepState step)
    {
        if (!TryReadInput(plan, ref step, 0, out float raw))
        {
            step.StateA = 0f;
            SetOutput(plan, ref step, 0, 0f, false);
            SetOutput(plan, ref step, 1, 0f, false);
            return;
        }

        float threshold = Math.Clamp(step.EvalParamBuffer[0].X, 0f, 1f);
        float hysteresis = Math.Clamp(step.EvalParamBuffer[1].X, 0f, 0.4f);
        bool invert = step.EvalParamBuffer[2].X >= 0.5f;

        float halfBand = hysteresis * 0.5f;
        float high = Math.Clamp(threshold + halfBand, 0f, 1f);
        float low = Math.Clamp(threshold - halfBand, 0f, high);

        bool wasOpen = step.StateA >= 0.5f;
        bool isOpen = wasOpen ? raw >= low : raw >= high;
        step.StateA = isOpen ? 1f : 0f;

        bool active = invert ? !isOpen : isOpen;
        bool rising = invert ? (wasOpen && !isOpen) : (!wasOpen && isOpen);
        SetOutput(plan, ref step, 0, active ? 1f : 0f, true);
        SetOutput(plan, ref step, 1, rising ? 1f : 0f, true);
    }

    private static void EvalSwitch(CompiledControlPlan plan, ref StepState step)
    {
        int mode = Math.Clamp((int)MathF.Round(step.EvalParamBuffer[0].X), 0, 1);
        bool manualB = step.EvalParamBuffer[1].X >= 0.5f;
        bool hasSelect = TryReadInput(plan, ref step, 2, out float sel);

        bool pickB;
        if (hasSelect)
        {
            if (mode == 1)
            {
                bool high = sel >= 0.5f;
                if (high && step.StateB < 0.5f)
                    step.StateA = step.StateA >= 0.5f ? 0f : 1f;
                step.StateB = high ? 1f : 0f;
                pickB = step.StateA >= 0.5f;
            }
            else
            {
                pickB = sel >= 0.5f;
            }
        }
        else
        {
            pickB = manualB;
            step.StateA = manualB ? 1f : 0f;
            step.StateB = 0f;
        }

        bool valid = TryReadInput(plan, ref step, pickB ? 1 : 0, out float chosen);
        SetOutput(plan, ref step, 0, valid ? chosen : 0f, valid);
    }

    private static void EvalCombine(CompiledControlPlan plan, ref StepState step, float dt)
    {
        int op = Math.Clamp((int)MathF.Round(step.EvalParamBuffer[0].X), 0, 5);
        float sum = 0f;
        float product = 1f;
        float minVal = float.MaxValue;
        float maxVal = float.MinValue;
        float sub = 0f;
        int count = 0;

        for (int i = 0; i < 4; i++)
        {
            if (!TryReadInput(plan, ref step, i, out float raw))
                continue;

            sum += raw;
            product *= raw;
            if (raw < minVal)
                minVal = raw;
            if (raw > maxVal)
                maxVal = raw;
            sub = count == 0 ? raw : sub - raw;
            count++;
        }

        if (count == 0)
        {
            step.CombineSmoothMask = 0;
            SetOutput(plan, ref step, 0, 0f, false);
            SetOutput(plan, ref step, 1, 0f, false);
            return;
        }

        float x = op switch
        {
            1 => sum / count,
            2 => product,
            3 => minVal,
            4 => maxVal,
            5 => sub,
            _ => sum,
        };
        if (!float.IsFinite(x))
            x = 0f;

        int stepCount = Math.Clamp((int)MathF.Round(step.EvalParamBuffer[1].X), 0, 6);
        bool hasGateStep = false;
        float gateVal = 0f;

        for (int i = 0; i < stepCount; i++)
        {
            ParamValue cfg = step.EvalParamBuffer[2 + i];
            byte bit = (byte)(1 << i);
            if (cfg.W < 0.5f)
            {
                step.CombineSmoothMask &= (byte)~bit;
                continue;
            }

            CombineStepOp stepOp = (CombineStepOp)Math.Clamp((int)MathF.Round(cfg.X), 0, (int)CombineStepOp.Gate);
            if (stepOp != CombineStepOp.Smooth)
                step.CombineSmoothMask &= (byte)~bit;

            switch (stepOp)
            {
                case CombineStepOp.Multiply:
                    x *= cfg.Y;
                    break;
                case CombineStepOp.Add:
                    x += cfg.Y;
                    break;
                case CombineStepOp.Subtract:
                    x -= cfg.Y;
                    break;
                case CombineStepOp.Divide:
                    x = MathF.Abs(cfg.Y) < 1e-6f ? 0f : x / cfg.Y;
                    break;
                case CombineStepOp.Smooth:
                {
                    float tau = Math.Max(0f, cfg.Y) * 0.001f;
                    if ((step.CombineSmoothMask & bit) == 0 || tau <= 0.0005f)
                    {
                        step.CombineSmoothMask |= bit;
                        step.CombineSmoothValues[i] = x;
                    }
                    else
                    {
                        float alpha = 1f - MathF.Exp(-dt / tau);
                        step.CombineSmoothValues[i] += (x - step.CombineSmoothValues[i]) * alpha;
                    }
                    x = step.CombineSmoothValues[i];
                    break;
                }
                case CombineStepOp.Clamp:
                    x = Math.Clamp(x, MathF.Min(cfg.Y, cfg.Z), MathF.Max(cfg.Y, cfg.Z));
                    break;
                case CombineStepOp.Invert:
                    x = 1f - x;
                    break;
                case CombineStepOp.Gate:
                    gateVal = x >= cfg.Y ? 1f : 0f;
                    hasGateStep = true;
                    x = gateVal;
                    break;
            }

            if (!float.IsFinite(x))
                x = 0f;
        }

        // Clear stale smooth history on removed steps so re-adding a step snaps cleanly.
        step.CombineSmoothMask &= (byte)((1 << stepCount) - 1);

        SetOutput(plan, ref step, 0, x, true);
        SetOutput(plan, ref step, 1, hasGateStep ? gateVal : (x >= 0.5f ? 1f : 0f), true);
    }

    private static bool TryReadInput(CompiledControlPlan plan, ref StepState step, int inputIndex, out float value,
        bool allowNonFinite = false)
    {
        if ((uint)inputIndex >= (uint)step.InputSlots.Length)
        {
            value = 0f;
            return false;
        }

        int slot = step.InputSlots[inputIndex];
        if ((uint)slot >= (uint)plan.SlotValid.Length || !plan.SlotValid[slot])
        {
            value = 0f;
            return false;
        }

        float raw = plan.SlotValues[slot];
        ControlInputScale scale = step.InputScales[inputIndex];
        if (!scale.IsIdentity)
        {
            float windowed = ModMap.Window(raw, scale.RangeMin, scale.RangeMax);
            float shaped = ModMap.Apply(scale.Curve, windowed);
            if (scale.Invert)
                shaped = 1f - shaped;
            value = ModMap.Signed(shaped, scale.Bipolar) * scale.Amount + scale.Offset;
        }
        else
        {
            value = raw;
        }

        if (!allowNonFinite && !float.IsFinite(value))
            value = 0f;
        return true;
    }

    private static void SetOutput(CompiledControlPlan plan, ref StepState step, int portIndex, float value, bool valid)
        => WriteRawOutput(plan, ref step, portIndex, float.IsFinite(value) ? value : 0f, valid);

    private static void WriteRawOutput(CompiledControlPlan plan, ref StepState step, int portIndex, float value, bool valid)
    {
        if ((uint)portIndex >= (uint)step.OutputCount)
            return;

        int slot = step.OutputStart + portIndex;
        plan.SlotValues[slot] = value;
        plan.SlotValid[slot] = valid;
    }

    private static float SampleBandGroup(ReadOnlySpan<float> bands, int group)
    {
        int start;
        int end;
        switch (group)
        {
            case 1: start = 0; end = 2; break;              // Sub
            case 2: start = 2; end = 5; break;              // Bass
            case 3: start = 5; end = 9; break;              // Mid
            case 4: start = 9; end = bands.Length; break;   // High
            default: start = 0; end = bands.Length; break;  // All
        }

        end = Math.Min(end, bands.Length);
        if (start >= end)
            return 0f;

        if (group == 0)
        {
            float peak = 0f;
            for (int i = start; i < end; i++)
                peak = MathF.Max(peak, Unit(bands[i]));
            return peak;
        }

        float total = 0f;
        for (int i = start; i < end; i++)
            total += Unit(bands[i]);
        return total / (end - start);
    }

    // Weighted average of bands overlapping a normalized frequency window [lowNorm, highNorm] over the
    // log-spaced band layout; partial edge overlap keeps the response smooth while dragging the range handles.
    private static float SampleBandRange(ReadOnlySpan<float> bands, float lowNorm, float highNorm)
    {
        int count = bands.Length;
        if (count == 0)
            return 0f;

        float low = float.IsFinite(lowNorm) ? Math.Clamp(lowNorm, 0f, 1f) : 0f;
        float high = float.IsFinite(highNorm) ? Math.Clamp(highNorm, 0f, 1f) : 1f;
        if (low > high)
            (low, high) = (high, low);

        float lo = low * count;
        float hi = high * count;
        if (hi - lo <= 1e-4f)
        {
            int index = Math.Clamp((int)lo, 0, count - 1);
            return Unit(bands[index]);
        }

        int first = Math.Max(0, (int)MathF.Floor(lo));
        int last = Math.Min(count - 1, (int)MathF.Ceiling(hi) - 1);
        float sum = 0f;
        float weightSum = 0f;
        for (int i = first; i <= last; i++)
        {
            float overlap = MathF.Min(hi, i + 1) - MathF.Max(lo, i);
            if (overlap <= 0f)
                continue;
            sum += Unit(bands[i]) * overlap;
            weightSum += overlap;
        }

        return weightSum > 0f ? sum / weightSum : 0f;
    }

    private static float Remap(float value, float inMin, float inMax, float outMin, float outMax)
    {
        float span = inMax - inMin;
        if (MathF.Abs(span) < 1e-6f)
            return outMin;

        float t = Math.Clamp((value - inMin) / span, 0f, 1f);
        return outMin + t * (outMax - outMin);
    }

    private static ParamValue AddOffset(ParamValue value, int component, float offset) => component switch
    {
        0 => new ParamValue(value.X + offset, value.Y, value.Z, value.W),
        1 => new ParamValue(value.X, value.Y + offset, value.Z, value.W),
        2 => new ParamValue(value.X, value.Y, value.Z + offset, value.W),
        _ => new ParamValue(value.X, value.Y, value.Z, value.W + offset),
    };

    private static void SplitCycles(double cycles, out long cycleIndex, out double phase)
    {
        if (!double.IsFinite(cycles))
        {
            cycleIndex = 0;
            phase = 0.0;
            return;
        }

        double bounded = Math.Clamp(cycles, -MaxCycleCount, MaxCycleCount);
        double edge = Math.Floor(bounded);
        cycleIndex = (long)edge;
        phase = bounded - edge;
    }

    private static float Unit(float value) => float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f;

    private enum ControlNodeOp
    {
        SourceAudio,
        AudioIn,
        AudioExtract,
        AudioReact,
        AudioFile,
        BeatReact,
        Sine,
        Random,
        MidiIn,
        Value,
        Beat,
        Math,
        MathAdd,
        MathSub,
        MathMul,
        MathDiv,
        Mix,
        Smooth,
        Gate,
        Switch,
        Combine,
        Custom,
        Compare,
        And,
        Or,
        Not,
        Branch,
        IsNaN,
        IsInfinite,
    }

    private readonly record struct ControlInputScale(
        bool IsIdentity,
        float Amount,
        float Offset,
        float RangeMin,
        float RangeMax,
        ModCurve Curve,
        bool Bipolar,
        bool Invert);

    private readonly record struct ControlParamEdge(
        int SourceSlot,
        int ParamIndex,
        float Scale,
        float OffsetScale,
        float RangeMin,
        float RangeMax,
        ModCurve Curve,
        bool Bipolar,
        bool Invert);

    private readonly record struct VideoEdgeTarget(
        int SourceSlot,
        int ParamIndex,
        int Component,
        float Scale,
        float OffsetScale,
        float RangeMin,
        float RangeMax,
        ModCurve Curve,
        bool Bipolar,
        bool Invert);

    private struct StepState
    {
        public int NodeIndex;
        public string InstanceId;
        public string EffectId;
        public ControlNodeOp Op;
        public bool Enabled;
        public string StreamKey;
        public string? AudioTargetAsset;
        public int SpectrumSourceStep;
        public ParamLayout ParamLayout;
        public ParamValue[] BaseParamBuffer;
        public ParamValue[] EvalParamBuffer;
        public int[] InputSlots;
        public ControlInputScale[] InputScales;
        public string[] OutputPortIds;
        public string[] OutputPortKeys;
        public int OutputStart;
        public int OutputCount;
        public int ParamModStart;
        public int ParamModCount;

        // Preallocated per-node state (envelope, previous sample, phase accumulator, clock counter).
        public float StateA;
        public float StateB;
        public float StateC;
        public bool HasBeatBaseline;
        public long LastBeatCount;
        public double PhaseAccumulator;
        public bool HasAccumulator;
        public bool TakeoverInitialized;
        public bool TakeoverPickedUp;
        public long CycleCounter;
        public byte CombineSmoothMask;
        public CombineSmoothBuffer CombineSmoothValues;
        public CustomNodeData? CustomData;
        public CustomExpression? CustomExpression;
        public string? CustomError;
    }

    [System.Runtime.CompilerServices.InlineArray(6)]
    private struct CombineSmoothBuffer
    {
        private float _element0;
    }

    private sealed class CompiledControlPlan
    {
        public static CompiledControlPlan Empty { get; } = new(
            Array.Empty<StepState>(),
            0,
            Array.Empty<ControlParamEdge>(),
            [0],
            Array.Empty<VideoEdgeTarget>());

        public StepState[] Steps { get; }
        public float[] SlotValues { get; }
        public bool[] SlotValid { get; }
        public ControlParamEdge[] ControlParamEdges { get; }
        public int[] VideoStart { get; }
        public VideoEdgeTarget[] VideoTargets { get; }

        private CompiledControlPlan(
            StepState[] steps,
            int totalSlots,
            ControlParamEdge[] controlParamEdges,
            int[] videoStart,
            VideoEdgeTarget[] videoTargets)
        {
            Steps = steps;
            SlotValues = totalSlots > 0 ? new float[totalSlots] : Array.Empty<float>();
            SlotValid = totalSlots > 0 ? new bool[totalSlots] : Array.Empty<bool>();
            ControlParamEdges = controlParamEdges;
            VideoStart = videoStart;
            VideoTargets = videoTargets;
        }

        public static CompiledControlPlan Build(SceneGraph graph, IReadOnlyList<IEffect> catalog, string deckTag)
        {
            IReadOnlyList<SceneNode> nodes = graph.Nodes;
            int nodeCount = nodes.Count;
            if (nodeCount == 0)
                return Empty;

            Dictionary<string, int> nodeIndexById = new(nodeCount, StringComparer.Ordinal);
            for (int i = 0; i < nodeCount; i++)
                nodeIndexById[nodes[i].InstanceId] = i;

            Dictionary<string, ControlEdge>? rerouteIncoming = null;
            foreach (ControlEdge edge in graph.ControlEdges)
            {
                if (nodeIndexById.TryGetValue(edge.ToInstanceId, out int toIdx)
                    && nodes[toIdx].Kind == NodeKind.Reroute)
                {
                    (rerouteIncoming ??= new Dictionary<string, ControlEdge>(StringComparer.Ordinal))[edge.ToInstanceId] = edge;
                }
            }

            HashSet<string>? wiredSources = null;
            foreach (ControlEdge edge in graph.ControlEdges)
            {
                if (TryResolveControlOrigin(edge, nodes, nodeIndexById, rerouteIncoming, out string originId, out _, out bool anyBypassed)
                    && !anyBypassed)
                {
                    (wiredSources ??= new HashSet<string>(StringComparer.Ordinal)).Add(originId);
                }
            }

            List<int> controlNodes = new();
            Dictionary<string, int> ctrlPosById = new(StringComparer.Ordinal);
            for (int i = 0; i < nodeCount; i++)
            {
                SceneNode node = nodes[i];
                if (node.Kind is NodeKind.Output or NodeKind.Reroute)
                    continue;
                if (ControlNodeCatalog.IsVideoAudioProducer(node) && (wiredSources is null || !wiredSources.Contains(node.InstanceId)))
                    continue;
                if (!ControlNodeCatalog.TryGetForNode(node, out _))
                    continue;

                ctrlPosById[node.InstanceId] = controlNodes.Count;
                controlNodes.Add(i);
            }

            if (controlNodes.Count == 0)
                return Empty;

            // Topological sort over control nodes using collapsed ControlEdges.
            int ctrlCount = controlNodes.Count;
            List<int>[] outgoing = new List<int>[ctrlCount];
            int[] inDegree = new int[ctrlCount];
            for (int i = 0; i < ctrlCount; i++)
                outgoing[i] = new List<int>();

            foreach (ControlEdge edge in graph.ControlEdges)
            {
                if (nodeIndexById.TryGetValue(edge.ToInstanceId, out int toNodeIdx) && nodes[toNodeIdx].Kind == NodeKind.Reroute)
                    continue;
                if (!TryResolveControlOrigin(edge, nodes, nodeIndexById, rerouteIncoming, out string originId, out _, out bool anyBypassed)
                    || anyBypassed)
                {
                    continue;
                }
                if (!ctrlPosById.TryGetValue(originId, out int fromCtrl)
                    || !ctrlPosById.TryGetValue(edge.ToInstanceId, out int toCtrl))
                {
                    continue;
                }

                outgoing[fromCtrl].Add(toCtrl);
                inDegree[toCtrl]++;
            }

            PriorityQueue<int, int> ready = new();
            for (int i = 0; i < ctrlCount; i++)
            {
                if (inDegree[i] == 0)
                    ready.Enqueue(i, i);
            }

            int[] order = new int[ctrlCount];
            int filled = 0;
            while (ready.TryDequeue(out int nextCtrl, out _))
            {
                order[filled++] = nextCtrl;
                foreach (int consumer in outgoing[nextCtrl])
                {
                    if (--inDegree[consumer] == 0)
                        ready.Enqueue(consumer, consumer);
                }
            }

            if (filled != ctrlCount)
                return Empty; // defensive: SceneGraph already prevents cycles

            StepState[] steps = new StepState[ctrlCount];
            Dictionary<string, int> stepById = new(ctrlCount, StringComparer.Ordinal);
            Dictionary<string, ControlNodeDescriptor> descById = new(ctrlCount, StringComparer.Ordinal);
            int totalSlots = 0;

            for (int s = 0; s < ctrlCount; s++)
            {
                int nodeIndex = controlNodes[order[s]];
                SceneNode node = nodes[nodeIndex];
                ControlNodeCatalog.TryGetForNode(node, out ControlNodeDescriptor desc);

                ParamLayout paramLayout = new(desc.Params);
                ParamValue[] baseBuffer = paramLayout.CreateBuffer();
                paramLayout.Resolve(node.Params, default, baseBuffer);
                ApplyRawValueParam(node, paramLayout, baseBuffer);
                ApplyCustomArgDefaults(node, desc.Custom, paramLayout, baseBuffer);

                CustomExpression? customExpression = null;
                string? customError = null;
                if (string.Equals(node.EffectId, ControlNodeCatalog.CustomId, StringComparison.Ordinal))
                {
                    CustomNodeData data = desc.Custom ?? CustomNodeData.CreateDefault(CustomNodeDomain.Control);
                    if (!CustomExpression.TryParse(data.Code, data.InputName, data.ArgNames(),
                            out customExpression, out customError))
                    {
                        customExpression = null;
                    }
                }

                int[] inputSlots = new int[desc.Inputs.Count];
                Array.Fill(inputSlots, -1);
                ControlInputScale[] inputScales = new ControlInputScale[desc.Inputs.Count];
                Array.Fill(inputScales, new ControlInputScale(true, 1f, 0f, 0f, 1f, ModCurve.Linear, false, false));
                string[] outputPortIds = new string[desc.Outputs.Count];
                string[] outputPortKeys = new string[desc.Outputs.Count];
                for (int p = 0; p < outputPortIds.Length; p++)
                {
                    outputPortIds[p] = desc.Outputs[p].Id;
                    outputPortKeys[p] = node.InstanceId + "/" + desc.Outputs[p].Id;
                }

                steps[s] = new StepState
                {
                    NodeIndex = nodeIndex,
                    InstanceId = node.InstanceId,
                    EffectId = node.EffectId,
                    Op = ControlNodeCatalog.IsVideoAudioProducer(node) ? ControlNodeOp.SourceAudio : MapOp(node.EffectId),
                    Enabled = node.Enabled,
                    StreamKey = AudioStreamKey.ResolveOwnStreamKey(deckTag, node),
                    AudioTargetAsset = node.AssetOf(AudioStreamKey.TargetAssetKey) ?? node.AssetOf(AssetPathKey.PathParamId),
                    SpectrumSourceStep = -1,
                    ParamLayout = paramLayout,
                    BaseParamBuffer = baseBuffer,
                    EvalParamBuffer = paramLayout.CreateBuffer(),
                    InputSlots = inputSlots,
                    InputScales = inputScales,
                    OutputPortIds = outputPortIds,
                    OutputPortKeys = outputPortKeys,
                    OutputStart = totalSlots,
                    OutputCount = desc.Outputs.Count,
                    CustomData = node.Custom,
                    CustomExpression = customExpression,
                    CustomError = customError,
                };

                totalSlots += desc.Outputs.Count;
                stepById[node.InstanceId] = s;
                descById[node.InstanceId] = desc;
            }

            // Wire incoming control->control edges and bucket video target edges.
            List<ControlParamEdge>[] paramModsPerStep = new List<ControlParamEdge>[ctrlCount];
            List<VideoEdgeTarget> videoTargets = new();
            List<int> videoOwners = new();

            foreach (ControlEdge edge in graph.ControlEdges)
            {
                if (nodeIndexById.TryGetValue(edge.ToInstanceId, out int toNodeIdx) && nodes[toNodeIdx].Kind == NodeKind.Reroute)
                    continue;
                if (!TryResolveControlOrigin(edge, nodes, nodeIndexById, rerouteIncoming, out string originId, out string originPortId, out bool anyBypassed)
                    || anyBypassed)
                {
                    continue;
                }
                if (!stepById.TryGetValue(originId, out int fromStep))
                    continue;

                ControlNodeDescriptor fromDesc = descById[originId];
                int fromPortIndex = IndexOfOutputPort(fromDesc, originPortId);
                if (fromPortIndex < 0)
                    continue;

                int sourceSlot = steps[fromStep].OutputStart + fromPortIndex;

                if (stepById.TryGetValue(edge.ToInstanceId, out int toStep))
                {
                    ControlNodeDescriptor toDesc = descById[edge.ToInstanceId];
                    int inPortIndex = IndexOfInputPort(toDesc, edge.ToTargetId);
                    if (inPortIndex >= 0)
                    {
                        steps[toStep].InputSlots[inPortIndex] = sourceSlot;
                        if (toDesc.Inputs[inPortIndex].Kind == PortKind.Spectrum)
                            steps[toStep].SpectrumSourceStep = fromStep;
                        bool identity = MathF.Abs(edge.Amount - 1f) < 1e-6f
                            && MathF.Abs(edge.Offset) < 1e-6f
                            && MathF.Abs(edge.RangeMin) < 1e-6f
                            && MathF.Abs(edge.RangeMax - 1f) < 1e-6f
                            && edge.Curve == ModCurve.Linear
                            && !edge.Bipolar
                            && !edge.Invert;
                        steps[toStep].InputScales[inPortIndex] = new ControlInputScale(
                            identity, edge.Amount, edge.Offset, edge.RangeMin, edge.RangeMax, edge.Curve, edge.Bipolar, edge.Invert);
                        continue;
                    }

                    int paramIdx = steps[toStep].ParamLayout.IndexOf(edge.ToTargetId);
                    if (paramIdx >= 0)
                    {
                        ParamDescriptor pDesc = steps[toStep].ParamLayout.Describe(paramIdx);
                        if (pDesc.SlotCount > 0)
                        {
                            float span = pDesc.Max - pDesc.Min;
                            float scale = ModMap.Scale(edge.Amount, span, edge.Bipolar);
                            float offsetScale = edge.Offset * span;
                            (paramModsPerStep[toStep] ??= new List<ControlParamEdge>()).Add(new ControlParamEdge(
                                sourceSlot, paramIdx, scale, offsetScale, edge.RangeMin, edge.RangeMax, edge.Curve, edge.Bipolar, edge.Invert));
                        }
                    }
                    continue;
                }

                if (!nodeIndexById.TryGetValue(edge.ToInstanceId, out int targetNodeIndex))
                    continue;

                IEffect? effect = FindEffect(catalog, nodes[targetNodeIndex].EffectId);
                if (effect is null)
                    continue;

                ParamLayout targetLayout = new(effect.Params);
                int targetParamIndex = targetLayout.IndexOf(edge.ToTargetId);
                if (targetParamIndex < 0)
                    continue;

                ParamDescriptor targetDesc = targetLayout.Describe(targetParamIndex);
                if (targetDesc.SlotCount <= 0 || edge.TargetComponent < 0 || edge.TargetComponent >= targetDesc.SlotCount)
                    continue;

                float targetSpan = targetDesc.Max - targetDesc.Min;
                float targetScale = ModMap.Scale(edge.Amount, targetSpan, edge.Bipolar);
                float targetOffset = edge.Offset * targetSpan;
                if (!float.IsFinite(targetScale) || !float.IsFinite(targetOffset))
                    continue;

                videoTargets.Add(new VideoEdgeTarget(
                    sourceSlot, targetParamIndex, edge.TargetComponent, targetScale, targetOffset,
                    edge.RangeMin, edge.RangeMax, edge.Curve, edge.Bipolar, edge.Invert));
                videoOwners.Add(targetNodeIndex);
            }

            List<ControlParamEdge> flatParamEdges = new();
            for (int s = 0; s < ctrlCount; s++)
            {
                // Propagate StreamKey in topological order from wired sources through FromNode/Auto consumers.
                if (steps[s].Op is ControlNodeOp.AudioIn or ControlNodeOp.AudioExtract
                    or ControlNodeOp.AudioReact or ControlNodeOp.BeatReact)
                {
                    SceneNode stepNode = nodes[steps[s].NodeIndex];
                    float sourceModeValue = SourceModeValue(steps[s].Op, steps[s].BaseParamBuffer);
                    AudioSourceMode mode = AudioStreamKey.ResolveMode(stepNode, sourceModeValue);
                    bool inherit = steps[s].Op switch
                    {
                        ControlNodeOp.AudioIn => false,
                        ControlNodeOp.AudioExtract => mode == AudioSourceMode.FromNode,
                        // Wired spectrum cable always wins for AudioReact/BeatReact; unwired FromNode stays silent.
                        ControlNodeOp.AudioReact or ControlNodeOp.BeatReact =>
                            steps[s].SpectrumSourceStep >= 0 || mode == AudioSourceMode.FromNode,
                        _ => false,
                    };
                    steps[s].StreamKey = inherit
                        ? (steps[s].SpectrumSourceStep >= 0
                            ? steps[steps[s].SpectrumSourceStep].StreamKey
                            : string.Empty)
                        : AudioStreamKey.ResolveOwnStreamKey(deckTag, stepNode, sourceModeValue);
                }

                if (paramModsPerStep[s] is not { Count: > 0 } list)
                    continue;

                steps[s].ParamModStart = flatParamEdges.Count;
                steps[s].ParamModCount = list.Count;
                flatParamEdges.AddRange(list);
            }

            int[] videoStart = new int[nodeCount + 1];
            for (int i = 0; i < videoOwners.Count; i++)
                videoStart[videoOwners[i] + 1]++;
            for (int i = 1; i <= nodeCount; i++)
                videoStart[i] += videoStart[i - 1];

            int[] cursor = (int[])videoStart.Clone();
            VideoEdgeTarget[] compiledVideoTargets = new VideoEdgeTarget[videoTargets.Count];
            for (int i = 0; i < videoTargets.Count; i++)
                compiledVideoTargets[cursor[videoOwners[i]]++] = videoTargets[i];

            return new CompiledControlPlan(
                steps,
                totalSlots,
                flatParamEdges.ToArray(),
                videoStart,
                compiledVideoTargets);
        }

        private static bool TryResolveControlOrigin(
            ControlEdge edge,
            IReadOnlyList<SceneNode> nodes,
            Dictionary<string, int> nodeIndexById,
            Dictionary<string, ControlEdge>? rerouteIncoming,
            out string originId,
            out string originPortId,
            out bool anyBypassed)
        {
            originId = edge.FromInstanceId;
            originPortId = edge.FromPortId;
            anyBypassed = edge.Bypass;
            if (rerouteIncoming is null)
                return nodeIndexById.TryGetValue(originId, out int directIdx) && nodes[directIdx].Kind != NodeKind.Reroute;

            int hops = 0;
            while (nodeIndexById.TryGetValue(originId, out int idx) && nodes[idx].Kind == NodeKind.Reroute)
            {
                if (++hops > nodes.Count || !rerouteIncoming.TryGetValue(originId, out ControlEdge? upstream))
                    return false;

                if (upstream.Bypass)
                    anyBypassed = true;
                originId = upstream.FromInstanceId;
                originPortId = upstream.FromPortId;
            }

            return nodeIndexById.TryGetValue(originId, out int finalIdx) && nodes[finalIdx].Kind != NodeKind.Reroute;
        }

        private static ControlNodeOp MapOp(string effectId) => effectId switch
        {
            ControlNodeCatalog.AudioInId => ControlNodeOp.AudioIn,
            ControlNodeCatalog.AudioExtractId => ControlNodeOp.AudioExtract,
            ControlNodeCatalog.AudioFileId => ControlNodeOp.AudioFile,
            ControlNodeCatalog.AudioReactId => ControlNodeOp.AudioReact,
            ControlNodeCatalog.BeatReactId => ControlNodeOp.BeatReact,
            ControlNodeCatalog.SineId => ControlNodeOp.Sine,
            ControlNodeCatalog.RandomId => ControlNodeOp.Random,
            ControlNodeCatalog.MidiInId => ControlNodeOp.MidiIn,
            ControlNodeCatalog.ValueId => ControlNodeOp.Value,
            ControlNodeCatalog.BeatId => ControlNodeOp.Beat,
            ControlNodeCatalog.MathAddId => ControlNodeOp.MathAdd,
            ControlNodeCatalog.MathSubId => ControlNodeOp.MathSub,
            ControlNodeCatalog.MathMulId => ControlNodeOp.MathMul,
            ControlNodeCatalog.MathDivId => ControlNodeOp.MathDiv,
            ControlNodeCatalog.MathId => ControlNodeOp.Math,
            ControlNodeCatalog.MixId => ControlNodeOp.Mix,
            ControlNodeCatalog.SmoothId => ControlNodeOp.Smooth,
            ControlNodeCatalog.GateId => ControlNodeOp.Gate,
            ControlNodeCatalog.SwitchId => ControlNodeOp.Switch,
            ControlNodeCatalog.CombineId => ControlNodeOp.Combine,
            ControlNodeCatalog.CustomId => ControlNodeOp.Custom,
            ControlNodeCatalog.CompareId => ControlNodeOp.Compare,
            ControlNodeCatalog.AndId => ControlNodeOp.And,
            ControlNodeCatalog.OrId => ControlNodeOp.Or,
            ControlNodeCatalog.NotId => ControlNodeOp.Not,
            ControlNodeCatalog.BranchId => ControlNodeOp.Branch,
            ControlNodeCatalog.IsNaNId => ControlNodeOp.IsNaN,
            ControlNodeCatalog.IsInfiniteId => ControlNodeOp.IsInfinite,
            _ => ControlNodeOp.Sine,
        };

        private static int IndexOfOutputPort(ControlNodeDescriptor descriptor, string portId)
        {
            for (int i = 0; i < descriptor.Outputs.Count; i++)
            {
                if (string.Equals(descriptor.Outputs[i].Id, portId, StringComparison.Ordinal))
                    return i;
            }
            return -1;
        }

        private static int IndexOfInputPort(ControlNodeDescriptor descriptor, string portId)
        {
            for (int i = 0; i < descriptor.Inputs.Count; i++)
            {
                if (string.Equals(descriptor.Inputs[i].Id, portId, StringComparison.Ordinal))
                    return i;
            }
            return -1;
        }

        private static IEffect? FindEffect(IReadOnlyList<IEffect> catalog, string effectId)
        {
            for (int i = 0; i < catalog.Count; i++)
            {
                if (string.Equals(catalog[i].Id, effectId, StringComparison.Ordinal))
                    return catalog[i];
            }
            return null;
        }
    }
}
