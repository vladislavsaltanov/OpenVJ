namespace OpenVJ.Plugin.Contract;

/// <summary>
/// Declarative descriptor for a video input port on an <see cref="IEffect"/>. Port index matches declaration order.
/// </summary>
public sealed record EffectInputPort(
    string Id,
    string Title,
    PortFallbackKind Fallback = PortFallbackKind.Transparent);
