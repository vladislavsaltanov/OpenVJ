namespace OpenVJ.Plugin.Contract;

// Phase-0 minimal definition; NOT ABI-final (spec §14: abiVersion: 1 freezes in Phase 3).
[Flags]
public enum OutputTargets
{
    None = 0,
    Preview = 1,
    Record = 2,
    Vcam = 4,
}
