namespace OpenVJ.Plugin.Contract;

// Phase-0 minimal definition; NOT ABI-final (spec §14: abiVersion: 1 freezes in Phase 3).
/// <summary>
/// Declared parameter of an effect. The settings popover (<c>⚙</c>) builds its controls from this record, so a
/// plugin never writes UI code. <paramref name="AutoDriven"/> marks a param the engine writes from the frame
/// context every frame (id <c>uTime</c> => time in seconds, <c>uFrame</c> => frame index); such params are
/// declared so the uniform layout is complete, and the UI never shows them. <paramref name="Description"/> is
/// the one-line explanation the palette, the card tooltip and the inspector show; it is metadata only and never
/// reaches the uniform block, a preset or the scheduler.
/// </summary>
public sealed record EffectParam(
    string Id, ParamType Type, string Title, object Default,
    float Min = 0f, float Max = 1f, float Step = 0.01f, bool AutoDriven = false,
    IReadOnlyList<string>? EnumLabels = null, string? Description = null);
