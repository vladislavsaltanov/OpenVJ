namespace OpenVJ.Plugin.Contract;

// Phase-0 minimal definition; NOT ABI-final (spec §14: abiVersion: 1 freezes in Phase 3).
public enum BlendMode
{
    Normal,
    Add,
    Screen,
    Multiply,
    Difference,
    Overlay,
    AlphaOver,
}
