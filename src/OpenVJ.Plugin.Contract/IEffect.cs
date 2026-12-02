namespace OpenVJ.Plugin.Contract;

/// <summary>Effect declaration: metadata plus instance factory. Schedulable outside the frame.</summary>
public interface IEffect
{
    string Id { get; }                  // "fx.rgb_shift"
    string Title { get; }               // "RGB Shift"
    EffectCategory Category { get; }   // Glitch | Feedback | Generator | Stylize | MaskKey | Composite
    bool IsVisible => true;            // palette metadata; hidden declarations remain registered for presets
    IReadOnlyList<EffectParam> Params { get; }
    IEffectInstance Create(IEffectHost host);
}
