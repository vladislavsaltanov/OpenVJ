namespace OpenVJ.Plugin.Contract;

// Phase-0 minimal definition; NOT ABI-final (spec §14: abiVersion: 1 freezes in Phase 3).
public readonly record struct FrameContext(long FrameIndex, double TimeSeconds);
