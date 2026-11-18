using OpenVJ.Audio;
using OpenVJ.Core.Modulation;

namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// Bridges the desktop audio path to the modulation matrix (spec §13): bands come from the loopback analyzer, MIDI
/// reads come from the controller stream once it is wired. The analyzer publishes the newest frame of values from its
/// own thread, so the matrix reads a snapshot and never blocks the capture side.
/// </summary>
internal sealed class AudioModulationInput : IModulationInput
{
    private readonly SpectrumAnalyzer _analyzer;

    public AudioModulationInput(SpectrumAnalyzer analyzer)
        => _analyzer = analyzer ?? throw new ArgumentNullException(nameof(analyzer));

    /// <summary>[Query] Latest band vector; true once the analyzer has produced a frame.</summary>
    public bool TryGetBands(out ReadOnlySpan<float> bands)
    {
        bands = _analyzer.Bands;
        return _analyzer.Frames > 0;
    }

    /// <summary>[Query] No MIDI adapter in this build: a controller has to be mapped, and that is the next wave.</summary>
    public bool TryGetController(int channel, int controller, out float value)
    {
        value = 0f;
        return false;
    }

    /// <summary>[Query] No note gate without a MIDI input; the matrix treats false as "source silent".</summary>
    public bool TryGetTrigger(int channel, out float gate, out float velocity)
    {
        gate = 0f;
        velocity = 0f;
        return false;
    }
}
