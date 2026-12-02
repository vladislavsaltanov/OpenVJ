namespace OpenVJ.Core.Midi;

/// <summary>What a physical MIDI control addresses (spec §12.2, §12.7).</summary>
public enum ControlTargetKind : byte
{
    NodeParam,
    NodeBypass,
    SelectBank,
    Crossfader,
    TapTempo,
    SelectDeck,
    ToggleRecord,
    TogglePause,
}

/// <summary>
/// Stable address of a bindable engine or transport control (spec §12.2). Immutable value type so bindings can be
/// compared, hashed and stored in <c>OpenVJ.map/1</c> without UI or reflection dependencies.
/// </summary>
public readonly record struct ControlTarget(
    ControlTargetKind Kind,
    string InstanceId = "",
    string ParamId = "",
    int Component = 0,
    int BankIndex = 0);
