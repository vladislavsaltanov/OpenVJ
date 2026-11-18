namespace OpenVJ.Core.Midi;

/// <summary>
/// One MIDI 1.0 channel message (spec §12.6, §12.7): a platform adapter publishes it into a preallocated ring and the
/// control layer drains the ring at the frame boundary, so the event path never allocates and never blocks.
/// <para>
/// <see cref="Channel"/> is the zero-based wire channel 0..15 and <see cref="Number"/> is the note or controller
/// number the message addresses. <see cref="Value"/> is 0..127 for every kind except <see cref="MidiKind.PitchBend"/>,
/// which carries the 14-bit value 0..16383 so a bend keeps the resolution the wheel sent.
/// </para>
/// </summary>
public readonly record struct MidiMessage(long TimestampNs, MidiKind Kind, int Channel, int Number, int Value)
{
    /// <summary>
    /// [Query] The 0..1 view every 7-bit route wants. A <see cref="MidiKind.PitchBend"/> value must be divided by
    /// 16383 instead, which is why the consumer scales by <see cref="Kind"/> rather than reading this blindly.
    /// </summary>
    public float Normalized => Value / 127f;
}
