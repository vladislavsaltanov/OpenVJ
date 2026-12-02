namespace OpenVJ.Control.Commands;

/// <summary>
/// What a queued command asks the frame loop to do. Transport kinds (<see cref="SelectBank"/>,
/// <see cref="SetCrossfader"/>, <see cref="TapTempo"/>) are declared here so the queue stays one type; the shell
/// slice that owns the transport applies them (spec §2.3.5).
/// </summary>
public enum CommandKind
{
    /// <summary>Write one parameter slot of one node (spec §7.3 modulation address, without the automation lane).</summary>
    SetParam,

    /// <summary>Bypass or un-bypass one node; the identity passthrough keeps the graph rendering.</summary>
    SetBypass,

    /// <summary>Switch the visible scene bank.</summary>
    SelectBank,

    /// <summary>Move the A/B crossfader.</summary>
    SetCrossfader,

    /// <summary>Register one tempo tap.</summary>
    TapTempo,

    /// <summary>Choose which deck the parameter and bypass commands address.</summary>
    SelectDeck,
}

/// <summary>
/// One command from the control side (UI, MIDI callback) to the frame loop. Fixed size and blittable, so a MIDI
/// callback can post one without allocating: the queue copies the struct and the render thread applies it at the
/// frame boundary, never through the UI thread (spec §2.3.5).
/// <para>
/// <see cref="Slot"/> is the scene node index. <see cref="ParamIndex"/> is the node's flattened uniform slot
/// (Float/Toggle/Enum = 1 slot, Vec2 = 2, Vec3 = 3, Color = 4, in declaration order), so one component of a
/// vector is addressable by itself. <see cref="Value2"/> carries the second component of a paired write;
/// <see cref="float.NaN"/> means "no second component".
/// </para>
/// </summary>
public readonly record struct FrameCommand(
    CommandKind Kind, int Slot, int ParamIndex, float Value, float Value2, long EnqueuedTimestamp = 0);
