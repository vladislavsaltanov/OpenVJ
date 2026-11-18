namespace OpenVJ.Core.Modulation;

/// <summary>
/// What drives a modulation source (spec phase-1 modulation v2): a clocked shape, a hashed random walk, an audio
/// band, or a MIDI control. The kind decides which fields of <see cref="ModSource"/> are live.
/// </summary>
public enum ModSourceKind
{
    Lfo,
    Random,
    Audio,
    Midi,
}
