namespace OpenVJ.Core.Modulation;

/// <summary>Which MIDI value a <see cref="ModSourceKind.Midi"/> source publishes (spec phase-1 modulation v2).</summary>
public enum MidiMode
{
    /// <summary>The normalized 0..1 value of one controller (CC) on one channel.</summary>
    Continuous,

    /// <summary>1 while a note is held on the channel, 0 otherwise.</summary>
    NoteGate,

    /// <summary>A 0..1 decaying pulse from the last note-on of the channel.</summary>
    NoteVelocity,
}
