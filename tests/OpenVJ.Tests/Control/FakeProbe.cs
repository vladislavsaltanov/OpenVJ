using OpenVJ.Core.Modulation;

namespace OpenVJ.Tests.Control;

/// <summary>Shared fake modulation input: audio bands, one controller and one gate for evaluator tests.</summary>
internal sealed class FakeProbe : IModulationInput
{
    public float[] Bands { get; set; } = [];
    public float Controller { get; set; }
    public float Gate { get; set; }

    public bool TryGetBands(out ReadOnlySpan<float> bands)
    {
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
