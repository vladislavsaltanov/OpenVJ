using OpenVJ.Plugin.Contract;

namespace OpenVJ.Core.Scene;

/// <summary>
/// Frame-path description of one declared parameter: where it lives in the packed uniform block and what range the
/// declaration allows. <see cref="Index"/> is the declaration order, which is also the address a modulator route
/// resolves to. <see cref="SlotBase"/> counts uniform-carrying declarations only (a Texture or Curve before it
/// consumes no slot), so it is exactly the address <c>FrameCommand.SetParam</c> expects; a modulator reads
/// <see cref="Min"/>/<see cref="Max"/> to scale its depth. Resolved once per bank, never on the hot path.
/// </summary>
public readonly record struct ParamDescriptor(
    int Index,
    string Id,
    ParamType Type,
    int SlotBase,
    int SlotCount,
    float Min,
    float Max);
