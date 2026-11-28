using OpenVJ.Control.Commands;
using OpenVJ.Core.Midi;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Control.Midi;

/// <summary>
/// Frame-boundary router from physical MIDI controls to engine commands and shell actions (spec §12.2, §12.7).
/// </summary>
public interface IControlRouter
{
    ControlTarget? PendingLearn { get; }

    IReadOnlyList<ControlMappingEntry> Bindings { get; }

    event Action<ControlTarget, ControlBinding>? LearnCompleted;

    void Bind(ControlTarget target, ControlBinding binding);

    bool Unbind(ControlTarget target);

    void Load(IReadOnlyList<ControlMappingEntry> entries);

    void BeginLearn(ControlTarget target);

    void CancelLearn();

    void ResetTakeover();

    void ApplyMidiBatch(
        ReadOnlySpan<MidiMessage> batch,
        SceneGraph graph,
        IReadOnlyList<IEffect> catalog,
        float crossfader,
        Action<FrameCommand> emitCommand,
        Action<ControlTargetKind>? emitShellAction = null);
}

/// <summary>
/// Zero-allocation frame-boundary MIDI router (spec §12.2, §12.6, §12.7). Binding mutations run under
/// <see cref="_gate"/> and publish a flat array snapshot with <see cref="Volatile"/>, so <see cref="ApplyMidiBatch"/>
/// walks an immutable array on the render thread without taking a lock or allocating.
/// </summary>
public sealed class ControlRouter : IControlRouter
{
    private const float TakeoverTolerance = 0.04f;
    private const float RelativeStep = 1f / 64f;

    private readonly object _gate = new();
    private readonly List<MutableEntry> _entries = new();
    private RuntimeEntry[] _snapshot = Array.Empty<RuntimeEntry>();
    private PendingLearnBox? _pendingLearn;

    public ControlTarget? PendingLearn => Volatile.Read(ref _pendingLearn)?.Target;

    public IReadOnlyList<ControlMappingEntry> Bindings
    {
        get
        {
            lock (_gate)
            {
                ControlMappingEntry[] result = new ControlMappingEntry[_entries.Count];
                for (int i = 0; i < _entries.Count; i++)
                    result[i] = new ControlMappingEntry(_entries[i].Target, _entries[i].Binding);
                return result;
            }
        }
    }

    public event Action<ControlTarget, ControlBinding>? LearnCompleted;

    /// <summary>
    /// [Command] Binds one physical control to one target (conflict-free: replaces any prior binding sharing either
    /// the target or the physical control).
    /// </summary>
    public void Bind(ControlTarget target, ControlBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);

        lock (_gate)
        {
            BindLocked(target, binding);
            PublishSnapshotLocked();
        }
    }

    public bool Unbind(ControlTarget target)
    {
        lock (_gate)
        {
            int removed = _entries.RemoveAll(entry => entry.Target == target);
            if (removed == 0)
                return false;

            PublishSnapshotLocked();
            return true;
        }
    }

    public void Load(IReadOnlyList<ControlMappingEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        lock (_gate)
        {
            _entries.Clear();
            for (int i = 0; i < entries.Count; i++)
                BindLocked(entries[i].Target, entries[i].Binding);
            PublishSnapshotLocked();
        }
    }

    public void BeginLearn(ControlTarget target)
        => Volatile.Write(ref _pendingLearn, new PendingLearnBox(target));

    public void CancelLearn()
        => Volatile.Write(ref _pendingLearn, null);

    /// <summary>[Command] Re-arms soft-takeover pickup after a bank switch or preset load.</summary>
    public void ResetTakeover()
    {
        RuntimeEntry[] snapshot = Volatile.Read(ref _snapshot);
        for (int i = 0; i < snapshot.Length; i++)
        {
            snapshot[i].State.PickedUp = false;
            snapshot[i].State.HasValue = false;
        }
    }

    /// <summary>
    /// [Command] Render thread, frame boundary: turns drained MIDI messages into <see cref="FrameCommand"/>s or shell
    /// actions. Completes an armed MIDI Learn on the first learnable gesture without allocating on steady-state runs.
    /// </summary>
    public void ApplyMidiBatch(
        ReadOnlySpan<MidiMessage> batch,
        SceneGraph graph,
        IReadOnlyList<IEffect> catalog,
        float crossfader,
        Action<FrameCommand> emitCommand,
        Action<ControlTargetKind>? emitShellAction = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(emitCommand);

        if (batch.IsEmpty)
            return;

        for (int i = 0; i < batch.Length; i++)
        {
            MidiMessage msg = batch[i];

            PendingLearnBox? learn = Volatile.Read(ref _pendingLearn);
            if (learn is not null && IsLearnable(msg) && Interlocked.CompareExchange(ref _pendingLearn, null, learn) == learn)
            {
                ControlBinding learned = DefaultBindingFor(learn.Target, msg);
                Bind(learn.Target, learned);
                LearnCompleted?.Invoke(learn.Target, learned);
            }

            RuntimeEntry[] snapshot = Volatile.Read(ref _snapshot);
            for (int e = 0; e < snapshot.Length; e++)
            {
                ref readonly RuntimeEntry entry = ref snapshot[e];
                if (!Matches(entry.Binding, msg))
                    continue;

                Dispatch(entry.Target, entry.Binding, entry.State, msg, graph, catalog, crossfader, emitCommand, emitShellAction);
            }
        }
    }

    private void BindLocked(ControlTarget target, ControlBinding binding)
    {
        _entries.RemoveAll(entry => entry.Target == target || SamePhysicalControl(entry.Binding, binding));
        _entries.Add(new MutableEntry(target, binding, new EntryState()));
    }

    private void PublishSnapshotLocked()
    {
        RuntimeEntry[] next = new RuntimeEntry[_entries.Count];
        for (int i = 0; i < _entries.Count; i++)
            next[i] = new RuntimeEntry(_entries[i].Target, _entries[i].Binding, _entries[i].State);
        Volatile.Write(ref _snapshot, next);
    }

    private static bool SamePhysicalControl(ControlBinding a, ControlBinding b)
        => a.Kind == b.Kind
            && a.Number == b.Number
            && (a.Channel == b.Channel || a.Channel == 0 || b.Channel == 0)
            && string.Equals(a.PortId, b.PortId, StringComparison.Ordinal);

    private static bool Matches(ControlBinding binding, in MidiMessage msg)
    {
        if (binding.Channel != 0 && binding.Channel != msg.Channel)
            return false;

        if (binding.Mode == BindMode.Momentary && binding.Kind == MidiKind.NoteOn && msg.Kind == MidiKind.NoteOff)
            return msg.Number == binding.Number;

        if (binding.Kind != msg.Kind)
            return false;

        return msg.Kind is MidiKind.PitchBend or MidiKind.ChannelPressure || msg.Number == binding.Number;
    }

    private static bool IsLearnable(in MidiMessage msg) => msg.Kind switch
    {
        MidiKind.NoteOn => msg.Value > 0,
        MidiKind.ControlChange or MidiKind.ProgramChange or MidiKind.PitchBend or MidiKind.ChannelPressure => true,
        _ => false,
    };

    private static ControlBinding DefaultBindingFor(ControlTarget target, in MidiMessage msg)
    {
        BindMode mode = msg.Kind switch
        {
            MidiKind.NoteOn or MidiKind.ProgramChange => target.Kind is ControlTargetKind.NodeBypass or ControlTargetKind.TogglePause or ControlTargetKind.ToggleRecord
                ? BindMode.Toggle
                : BindMode.Trigger,
            _ => target.Kind is ControlTargetKind.NodeBypass or ControlTargetKind.TogglePause or ControlTargetKind.ToggleRecord
                ? BindMode.Toggle
                : BindMode.Direct,
        };

        return new ControlBinding(string.Empty, msg.Kind, msg.Channel, msg.Number, mode, MappingCurve.Linear, 0f, 1f,
            SoftTakeover: target.Kind is ControlTargetKind.NodeParam or ControlTargetKind.Crossfader);
    }

    private static void Dispatch(
        ControlTarget target,
        ControlBinding binding,
        EntryState state,
        in MidiMessage msg,
        SceneGraph graph,
        IReadOnlyList<IEffect> catalog,
        float crossfader,
        Action<FrameCommand> emitCommand,
        Action<ControlTargetKind>? emitShellAction)
    {
        switch (target.Kind)
        {
            case ControlTargetKind.TapTempo:
                if (IsGateHigh(msg))
                    emitCommand(new FrameCommand(CommandKind.TapTempo, 0, 0, 0f, float.NaN));
                break;

            case ControlTargetKind.SelectBank:
                if (IsGateHigh(msg))
                    emitCommand(new FrameCommand(CommandKind.SelectBank, target.BankIndex, 0, 0f, float.NaN));
                break;

            case ControlTargetKind.SelectDeck:
                if (IsGateHigh(msg))
                    emitCommand(new FrameCommand(CommandKind.SelectDeck, target.BankIndex & 1, 0, 0f, float.NaN));
                break;

            case ControlTargetKind.ToggleRecord:
            case ControlTargetKind.TogglePause:
                if (IsGateHigh(msg))
                    emitShellAction?.Invoke(target.Kind);
                break;

            case ControlTargetKind.Crossfader:
                if (TryComputeNormalized(binding, state, msg, crossfader, out float nextFader))
                    emitCommand(new FrameCommand(CommandKind.SetCrossfader, 0, 0, Math.Clamp(nextFader, 0f, 1f), float.NaN));
                break;

            case ControlTargetKind.NodeBypass:
                if (TryResolveNode(graph, target.InstanceId, out int nodeIndex, out SceneNode? node))
                {
                    float current = node!.Enabled ? 1f : 0f;
                    if (binding.Mode == BindMode.Toggle)
                    {
                        if (IsGateHigh(msg))
                        {
                            float nextEnabled = current >= 0.5f ? 0f : 1f;
                            emitCommand(new FrameCommand(CommandKind.SetBypass, nodeIndex, 0, nextEnabled, float.NaN));
                        }
                    }
                    else if (TryComputeNormalized(binding, state, msg, current, out float nextEnabled))
                    {
                        emitCommand(new FrameCommand(CommandKind.SetBypass, nodeIndex, 0, nextEnabled >= 0.5f ? 1f : 0f, float.NaN));
                    }
                }
                break;

            case ControlTargetKind.NodeParam:
                if (TryResolveParam(graph, catalog, target, out int nSlot, out int pSlot, out float pMin, out float pMax, out float pCurrent))
                {
                    float span = pMax - pMin;
                    float currentNorm = span > 1e-6f ? Math.Clamp((pCurrent - pMin) / span, 0f, 1f) : 0f;
                    if (TryComputeNormalized(binding, state, msg, currentNorm, out float nextNorm))
                    {
                        state.HasValue = true;
                        state.LastNorm = nextNorm;
                        float mapped = pMin + span * nextNorm;
                        emitCommand(new FrameCommand(CommandKind.SetParam, nSlot, pSlot, mapped, float.NaN));
                    }
                }
                break;
        }
    }

    private static bool TryComputeNormalized(
        ControlBinding binding,
        EntryState state,
        in MidiMessage msg,
        float currentNorm,
        out float resultNorm)
    {
        resultNorm = currentNorm;

        switch (binding.Mode)
        {
            case BindMode.Toggle:
                if (!IsGateHigh(msg))
                    return false;
                state.ToggleOn = !state.ToggleOn;
                resultNorm = state.ToggleOn ? binding.Max : binding.Min;
                return true;

            case BindMode.Trigger:
                if (!IsGateHigh(msg))
                    return false;
                resultNorm = binding.Max;
                return true;

            case BindMode.Momentary:
                resultNorm = IsGateHigh(msg) ? binding.Max : binding.Min;
                return true;

            case BindMode.Relative:
                int delta = msg.Value switch
                {
                    > 0 and < 64 => msg.Value,
                    >= 65 and < 96 => -(msg.Value - 64), // sign-bit relative (spec §12.2: 1 / 65)
                    >= 96 and <= 127 => -(128 - msg.Value), // 7-bit two's complement
                    _ => 0,
                };
                if (delta == 0)
                    return false;
                resultNorm = Math.Clamp(currentNorm + delta * RelativeStep, Math.Min(binding.Min, binding.Max), Math.Max(binding.Min, binding.Max));
                return true;

            case BindMode.Direct:
            default:
                float raw = msg.Kind == MidiKind.PitchBend ? msg.Value / 16383f : msg.Value / 127f;
                float curved = binding.Curve == MappingCurve.Exponential ? raw * raw : raw;
                float scaled = binding.Min + (binding.Max - binding.Min) * curved;
                if (binding.SoftTakeover && !state.PickedUp)
                {
                    if (MathF.Abs(scaled - currentNorm) > TakeoverTolerance)
                        return false;
                    state.PickedUp = true;
                }
                resultNorm = scaled;
                return true;
        }
    }

    private static bool IsGateHigh(in MidiMessage msg) => msg.Kind switch
    {
        MidiKind.NoteOff => false,
        MidiKind.NoteOn => msg.Value > 0,
        MidiKind.ControlChange => msg.Value >= 64,
        MidiKind.ProgramChange => true,
        MidiKind.PitchBend => msg.Value > 8192,
        MidiKind.ChannelPressure => msg.Value >= 64,
        _ => false,
    };

    private static bool TryResolveNode(SceneGraph graph, string instanceId, out int index, out SceneNode? node)
    {
        for (int i = 0; i < graph.Nodes.Count; i++)
        {
            if (string.Equals(graph.Nodes[i].InstanceId, instanceId, StringComparison.Ordinal))
            {
                index = i;
                node = graph.Nodes[i];
                return true;
            }
        }

        index = -1;
        node = null;
        return false;
    }

    private static bool TryResolveParam(
        SceneGraph graph,
        IReadOnlyList<IEffect> catalog,
        ControlTarget target,
        out int nodeSlot,
        out int paramSlot,
        out float min,
        out float max,
        out float current)
    {
        nodeSlot = -1;
        paramSlot = -1;
        min = 0f;
        max = 1f;
        current = 0f;

        if (!TryResolveNode(graph, target.InstanceId, out int index, out SceneNode? node) || node is null)
            return false;

        IEffect? effect = null;
        for (int i = 0; i < catalog.Count; i++)
        {
            if (string.Equals(catalog[i].Id, node.EffectId, StringComparison.Ordinal))
            {
                effect = catalog[i];
                break;
            }
        }

        IReadOnlyList<EffectParam>? declared = effect?.Params;
        if (declared is null && node.Kind.IsControl() && ControlNodeCatalog.TryGet(node.EffectId, out ControlNodeDescriptor? control))
            declared = control.Params;
        if (declared is null)
            return false;

        int slot = 0;
        for (int i = 0; i < declared.Count; i++)
        {
            EffectParam p = declared[i];
            int width = ParamValue.SlotCountOf(p.Type);
            if (string.Equals(p.Id, target.ParamId, StringComparison.Ordinal))
            {
                if (width <= 0 || (uint)target.Component >= (uint)width)
                    return false;

                nodeSlot = index;
                paramSlot = slot + target.Component;
                min = MathF.Min(p.Min, p.Max);
                max = MathF.Max(p.Min, p.Max);
                ParamValue val = node.Params.TryGetValue(p.Id, out ParamValue stored)
                    ? stored
                    : ParamLayout.ToParamValue(p.Default);
                current = target.Component switch
                {
                    0 => val.X,
                    1 => val.Y,
                    2 => val.Z,
                    _ => val.W,
                };
                return true;
            }

            slot += width;
        }

        return false;
    }

    private sealed class PendingLearnBox(ControlTarget target)
    {
        public ControlTarget Target { get; } = target;
    }

    private sealed class EntryState
    {
        public bool PickedUp;
        public bool ToggleOn;
        public bool HasValue;
        public float LastNorm;
    }

    private sealed class MutableEntry(ControlTarget target, ControlBinding binding, EntryState state)
    {
        public ControlTarget Target { get; } = target;
        public ControlBinding Binding { get; } = binding;
        public EntryState State { get; } = state;
    }

    private readonly record struct RuntimeEntry(ControlTarget Target, ControlBinding Binding, EntryState State);
}
