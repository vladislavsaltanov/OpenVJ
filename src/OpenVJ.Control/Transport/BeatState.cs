namespace OpenVJ.Control.Transport;

/// <summary>
/// Immutable snapshot of the beat grid at one timestamp. Every field derives from the clock's anchor and that
/// timestamp, so reading the same instant twice yields the same state (spec §12.4) — no per-frame accumulation.
/// </summary>
public readonly record struct BeatState(
    long Bar,
    int BeatInBar,
    double BeatPhase,
    double Bpm,
    double SecondsPerBeat,
    int BeatsPerBar)
{
    /// <summary>
    /// [Query] Beat position since bar 0 as one number. Tempo-synced modulators multiply this by their rate, so
    /// two LFOs on the same frame observe the same phase (spec §7.3).
    /// </summary>
    public double ContinuousBeats => Bar * BeatsPerBar + BeatInBar + BeatPhase;
}
