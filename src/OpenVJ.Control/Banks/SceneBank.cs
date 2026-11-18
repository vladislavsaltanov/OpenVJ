using OpenVJ.Control.Modulation;
using OpenVJ.Core.Scene;

namespace OpenVJ.Control.Banks;

/// <summary>
/// One scene slot (spec §12.3): the validated graph, its modulation routes and the identity a preset stores.
/// Immutable — a live edit clones the graph, so the bank stays the snapshot it was loaded from.
/// </summary>
public sealed record SceneBank(
    string Id,
    string Title,
    SceneGraph Graph,
    IReadOnlyList<Modulator> Modulators);
