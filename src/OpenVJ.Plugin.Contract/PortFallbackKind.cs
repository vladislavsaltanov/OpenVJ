namespace OpenVJ.Plugin.Contract;

/// <summary>
/// Safe 1x1 fallback texture bound when a named input port on a multi-input effect has no wired producer.
/// Ensures shaders never sample uninitialized slots or divide by unguarded zeros.
/// </summary>
public enum PortFallbackKind
{
    /// <summary>Premultiplied opaque black (0, 0, 0, 1) — neutral for add/mask/RGB channel inputs.</summary>
    Black = 0,

    /// <summary>Premultiplied opaque white (1, 1, 1, 1) — neutral for multiply and optional alpha combine.</summary>
    White = 1,

    /// <summary>Mid-gray (0.5, 0.5, 0.5, 1) — zero-offset center for displacement/UV warp maps.</summary>
    Gray05 = 2,

    /// <summary>Transparent black (0, 0, 0, 0) — backward-compatible empty slot default.</summary>
    Transparent = 3,
}
