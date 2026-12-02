namespace OpenVJ.Core.Midi;

/// <summary>How an incoming MIDI message drives a bound target (spec §12.2).</summary>
public enum BindMode : byte
{
    Direct,
    Toggle,
    Trigger,
    Momentary,
    Relative,
}

/// <summary>Response curve applied to a normalized MIDI control before mapping into [Min, Max].</summary>
public enum MappingCurve : byte
{
    Linear,
    Exponential,
}

/// <summary>
/// One physical MIDI binding (spec §12.2, §12.7). Channel 0 acts as omni in this model (matching
/// <c>ModSource</c>); <see cref="SoftTakeover"/> prevents parameter jumps when a knob position disagrees with a
/// freshly loaded bank.
/// </summary>
public sealed record ControlBinding(
    string PortId,
    MidiKind Kind,
    int Channel,
    int Number,
    BindMode Mode = BindMode.Direct,
    MappingCurve Curve = MappingCurve.Linear,
    float Min = 0f,
    float Max = 1f,
    bool SoftTakeover = false);

/// <summary>Paired target and binding serialized into <c>OpenVJ.map/1</c>.</summary>
public sealed record ControlMappingEntry(ControlTarget Target, ControlBinding Binding);
