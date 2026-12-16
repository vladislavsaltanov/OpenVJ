using OpenVJ.Core.Modulation;

namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// The one <see cref="IModulationInput"/> the frame path hands to
/// <see cref="OpenVJ.Control.Modulation.ModulationMatrix.Input"/> (spec phase-1 MIDI): audio bands come from the
/// loopback analyzer, controller and note reads from the MIDI view. Both halves are separate objects on purpose — the
/// analyzer is fed by the capture thread and the MIDI view by the frame pump, so neither has to know about the other.
/// <para>
/// A null half answers "not seen" for every read, which the matrix already treats as silence: no analyzer, no
/// controller, or a controller that failed to open degrades the look instead of failing the frame.
/// </para>
/// </summary>
internal sealed class CompositeModulationInput : IModulationInput
{
    private readonly IModulationInput? _audio;
    private readonly IModulationInput? _midi;

    /// <param name="audio">Band half; null when no analyzer is running.</param>
    /// <param name="midi">Controller and note half; null when no MIDI input is open.</param>
    public CompositeModulationInput(IModulationInput? audio, IModulationInput? midi)
    {
        _audio = audio;
        _midi = midi;
    }

    /// <summary>[Query] Bands from the analyzer half; false when there is none or it has no frame yet.</summary>
    public bool TryGetBands(out ReadOnlySpan<float> bands)
    {
        if (_audio is null)
        {
            bands = default;
            return false;
        }

        return _audio.TryGetBands(out bands);
    }

    /// <summary>[Query] Strictly keyed band snapshot forwarded to the audio half without falling back to global bands.</summary>
    public bool TryGetBands(string streamKey, out ReadOnlySpan<float> bands)
    {
        if (_audio is null)
        {
            bands = default;
            return false;
        }

        return _audio.TryGetBands(streamKey, out bands);
    }

    /// <summary>[Query] Strictly keyed beat snapshot forwarded to the audio half.</summary>
    public bool TryGetBeat(string streamKey, out BeatSnapshot beat)
    {
        if (_audio is null)
        {
            beat = default;
            return false;
        }

        return _audio.TryGetBeat(streamKey, out beat);
    }

    /// <summary>[Query] Controller values from the MIDI half; false when no controller is open or it never moved that control.</summary>
    public bool TryGetController(int channel, int controller, out float value)
    {
        if (_midi is null)
        {
            value = 0f;
            return false;
        }

        return _midi.TryGetController(channel, controller, out value);
    }

    /// <summary>[Query] Note gate and velocity pulse from the MIDI half; false when no note was ever seen.</summary>
    public bool TryGetTrigger(int channel, out float gate, out float velocity)
    {
        if (_midi is null)
        {
            gate = 0f;
            velocity = 0f;
            return false;
        }

        return _midi.TryGetTrigger(channel, out gate, out velocity);
    }
}
