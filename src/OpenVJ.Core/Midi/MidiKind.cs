namespace OpenVJ.Core.Midi;

/// <summary>
/// The channel-voice messages the modulation path maps (spec §12.7): a note edge, a controller move, and the three
/// values a pad or keyboard controller sends besides them. Declared in Core with <see cref="MidiMessage"/> so a
/// platform adapter and the control layer agree on one vocabulary without either of them referencing the other.
/// </summary>
public enum MidiKind : byte
{
    NoteOn,
    NoteOff,
    ControlChange,
    ProgramChange,

    /// <summary>The 14-bit wheel: <see cref="MidiMessage.Value"/> carries 0..16383, 8192 being centre.</summary>
    PitchBend,

    /// <summary>Channel aftertouch: one 7-bit data byte, the pressure.</summary>
    ChannelPressure,
}
