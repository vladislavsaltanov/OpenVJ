using OpenVJ.Core.Modulation;

namespace OpenVJ.Tests.Control;

/// <summary>Shared fake modulation input: audio bands, one controller and one gate for evaluator tests.</summary>
internal sealed class FakeProbe : IModulationInput
{
    public float[] Bands { get; set; } = [];
    public Dictionary<string, float[]> StreamBands { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, BeatSnapshot> StreamBeats { get; } = new(StringComparer.Ordinal);
    public bool StrictStreams { get; set; }
    public float Controller { get; set; }
    public float Gate { get; set; }

    public bool TryGetBeat(string streamKey, out BeatSnapshot beat)
        => StreamBeats.TryGetValue(streamKey, out beat);

    public bool TryGetBands(out ReadOnlySpan<float> bands)
    {
        bands = Bands;
        return Bands.Length > 0;
    }

    public bool TryGetBands(string streamKey, out ReadOnlySpan<float> bands)
    {
        if (StrictStreams || StreamBands.Count > 0)
        {
            if (StreamBands.TryGetValue(streamKey, out float[]? match) && match.Length > 0)
            {
                bands = match;
                return true;
            }
            bands = default;
            return false;
        }

        bands = Bands;
        return Bands.Length > 0;
    }

    public bool TryGetController(int channel, int controller, out float value)
    {
        value = Controller;
        return true;
    }

    public bool TryGetTrigger(int channel, out float gate, out float velocity)
    {
        gate = Gate;
        velocity = Gate;
        return true;
    }
}
