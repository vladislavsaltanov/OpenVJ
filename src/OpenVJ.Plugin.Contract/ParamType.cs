namespace OpenVJ.Plugin.Contract;

// Phase-0 minimal definition; NOT ABI-final (spec §14: abiVersion: 1 freezes in Phase 3).
public enum ParamType
{
    Float,
    Vec2,
    Vec3,
    Color,
    Enum,
    Toggle,
    Texture,
    Curve,
    Gradient,
}
