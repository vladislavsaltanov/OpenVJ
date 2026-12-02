namespace OpenVJ.Core.Modulation;

/// <summary>
/// One source instance (spec phase-1 modulation v2): a driver that many routes read, so a single LFO can move
/// several parameters and is edited in one place. Immutable and JSON-friendly, so a preset stores exactly what the
/// editor shows.
/// <para>
/// Which fields are live depends on <see cref="Kind"/>: <see cref="Shape"/>/<see cref="RateHz"/>/
/// <see cref="TempoSynced"/> for <see cref="ModSourceKind.Lfo"/>, <see cref="Random"/>/<see cref="Seed"/> for
/// <see cref="ModSourceKind.Random"/>, <see cref="Band"/>/<see cref="Threshold"/>/<see cref="TriggerOnly"/> for
/// <see cref="ModSourceKind.Audio"/>, and the MIDI trio for <see cref="ModSourceKind.Midi"/>.
/// </para>
/// <para>
/// <see cref="RateHz"/> reads as cycles per beat when <see cref="TempoSynced"/> and as cycles per second otherwise.
/// <see cref="AttackMs"/>/<see cref="ReleaseMs"/> belong to the analysis side — the band value this engine receives
/// is already enveloped — and are stored here only so a preset keeps the owner's setting.
/// </para>
/// </summary>
public sealed record ModSource(
    string Id,
    ModSourceKind Kind,
    string Title,
    LfoShape Shape = LfoShape.Sine,
    double RateHz = 0.5,
    bool TempoSynced = false,
    RandomMode Random = RandomMode.Hold,
    int Seed = 0,
    int Band = 0,
    float Threshold = 0.15f,
    float AttackMs = 10f,
    float ReleaseMs = 180f,
    bool TriggerOnly = false,
    int MidiChannel = 0,
    int MidiController = 74,
    MidiMode Midi = MidiMode.Continuous);
