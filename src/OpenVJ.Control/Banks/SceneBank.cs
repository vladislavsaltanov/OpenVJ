using OpenVJ.Core.Modulation;
using OpenVJ.Core.Scene;

namespace OpenVJ.Control.Banks;

/// <summary>
/// One scene slot (spec §12.3): the validated graph, the modulation sources it shares and the routes that read them,
/// plus the identity a preset stores. Immutable — a live edit clones the graph, so the bank stays the snapshot it
/// was loaded from. The pad grid shows one of these per slot, and <c>CommandKind.SelectBank</c> addresses a slot by
/// index, so the order the shell hands them over in is the order the pads appear in.
/// <para>
/// Sources are shared by fan-out: several routes may name one source. Both lists are nullable so a bank built by
/// code that predates modulation (or a deserialized preset without the field) still loads and simply runs clean.
/// </para>
/// </summary>
public sealed record SceneBank(
    string Id,
    string Title,
    SceneGraph Graph,
    IReadOnlyList<ModSource>? Sources = null,
    IReadOnlyList<ModRoute>? Routes = null);
