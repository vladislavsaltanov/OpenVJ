namespace OpenVJ.Control.Modulation;

/// <summary>Available LFO curves (spec §7.3). <see cref="NoiseHold"/> reads its value from the cycle index, not time.</summary>
public enum LfoShape
{
    Sine,
    Triangle,
    Saw,
    Square,
    NoiseHold,
}
