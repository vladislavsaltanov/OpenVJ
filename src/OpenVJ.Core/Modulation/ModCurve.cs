namespace OpenVJ.Core.Modulation;

/// <summary>
/// Remap applied to a route's normalized source value before the depth scale (spec phase-1 modulation v2): the
/// owner's "map" knob. Every curve keeps the <c>0..1</c> domain and its midpoint behaviour is pinned by the tests.
/// </summary>
public enum ModCurve
{
    /// <summary><c>x</c>: the value passes through.</summary>
    Linear,

    /// <summary><c>x*x</c>: small values stay small, the top of the range is emphasised.</summary>
    Exponential,

    /// <summary><c>sqrt(x)</c>: small values are lifted, the top is compressed.</summary>
    Logarithmic,

    /// <summary>Hard step at the midpoint: <c>0</c> below half, <c>1</c> at and above it.</summary>
    Square,

    /// <summary><c>x*x*(3-2x)</c>: ease-in/ease-out, the classic S.</summary>
    SCurve,
}
