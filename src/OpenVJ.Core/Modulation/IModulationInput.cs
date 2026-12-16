namespace OpenVJ.Core.Modulation;

/// <summary>
/// Per-frame values a probe-fed modulation source reads: audio band energy, MIDI controllers, notes. Declared in
/// Core so the audio analysis and the MIDI platform layer can publish it while the control layer consumes it —
/// Core never references Control, so the seam lives here and not with the sources.
/// <para>
/// Implementations update on their own thread and publish the latest frame of values; a missing input makes its
/// sources contribute nothing, so an absent analyzer or an unplugged controller degrades the look instead of
/// failing the frame. Queries are read on the render thread and must not allocate or block.
/// </para>
/// </summary>
public interface IModulationInput
{
    /// <summary>[Query] Normalized 0..1 energy per band; false when no analyzer is running.</summary>
    bool TryGetBands(out ReadOnlySpan<float> bands);

    /// <summary>
    /// [Query] Normalized 0..1 energy per band for a specific <paramref name="streamKey"/>; defaults to
    /// <see cref="TryGetBands(out ReadOnlySpan{float})"/> only for legacy/test probes that do not partition streams.
    /// </summary>
    bool TryGetBands(string streamKey, out ReadOnlySpan<float> bands) => TryGetBands(out bands);

    /// <summary>[Query] Beat tracker readouts for a specific stream; false when no analyzer is running for it.</summary>
    bool TryGetBeat(string streamKey, out BeatSnapshot beat)
    {
        beat = default;
        return false;
    }

    /// <summary>[Query] Normalized 0..1 controller value; false when no such controller is bound or seen.</summary>
    bool TryGetController(int channel, int controller, out float value);

    /// <summary>[Query] 0..1 gate (held note) and 0..1 decaying pulse (last note-on) for a channel.</summary>
    bool TryGetTrigger(int channel, out float gate, out float velocity);
}

/// <summary>Lock-free snapshot of the beat tracker state for one audio stream.</summary>
public readonly record struct BeatSnapshot(
    float Pulse,
    float Phase,
    float Tempo,
    float Confidence,
    long BeatCount,
    float Strength);
