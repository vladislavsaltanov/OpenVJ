namespace OpenVJ.Plugin.Contract;

/// <summary>Effect declaration: metadata plus instance factory. Schedulable outside the frame.</summary>
public interface IEffect
{
    private static readonly EffectInputPort[] DefaultSingleInput =
    [
        new("in", "Вход", PortFallbackKind.Transparent),
    ];

    string Id { get; }                  // "fx.rgb_shift"
    string Title { get; }               // "RGB Shift"
    EffectCategory Category { get; }   // Glitch | Feedback | Generator | Stylize | MaskKey | Composite | Math
    bool IsVisible => true;            // palette metadata; hidden declarations remain registered for presets

    /// <summary>One-line explanation shown by the palette and the node card; empty means "no text declared".</summary>
    string Description => string.Empty;

    IReadOnlyList<EffectInputPort> InputPorts => DefaultSingleInput;
    IReadOnlyList<EffectParam> Params { get; }
    IEffectInstance Create(IEffectHost host);
}
