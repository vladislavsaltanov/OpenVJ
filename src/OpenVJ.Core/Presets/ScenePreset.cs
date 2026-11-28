using OpenVJ.Core.Modulation;
using OpenVJ.Core.Scene;

namespace OpenVJ.Core.Presets;

/// <summary>
/// A bank slot's saved scene (spec §11.3, §14). <see cref="SchemaId"/> pins the wire contract: the UI and the
/// Phase-2 tools read the JSON by key name, so the document is versioned separately from the binary ABI.
/// </summary>
public sealed class ScenePreset
{
    /// <summary>Wire schema of this build; the numeric part is <see cref="CurrentSchemaVersion"/>.</summary>
    public const string SchemaId = "scene/3";

    /// <summary>Only <c>schemaVersion</c> this build writes.</summary>
    public const int CurrentSchemaVersion = 3;

    /// <summary>Legacy wire schema automatically migrated to <see cref="SchemaId"/> on load.</summary>
    public const string LegacySchemaId = "scene/2";

    /// <summary>Supported legacy <c>schemaVersion</c>.</summary>
    public const int LegacySchemaVersion = 2;

    /// <summary>Stable bank id; also the file stem the UI saves under.</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>User-facing name (may be Cyrillic); never used for lookup.</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>Document version copied into the JSON; anything but <see cref="CurrentSchemaVersion"/> is refused.</summary>
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>Validated DAG; a bank slot may hold <see cref="SceneGraph.Empty"/>.</summary>
    public SceneGraph Graph { get; init; } = SceneGraph.Empty;

    /// <summary>Optional multi-bank show snapshot; when empty, <see cref="Graph"/> is the sole scene.</summary>
    public IReadOnlyList<PresetBank> Banks { get; init; } = Array.Empty<PresetBank>();

    /// <summary>Shared modulation sources for single-graph presets (multi-bank presets carry sources per bank).</summary>
    public IReadOnlyList<ModSource> Sources { get; init; } = Array.Empty<ModSource>();

    /// <summary>Modulation routes for single-graph presets.</summary>
    public IReadOnlyList<ModRoute> Routes { get; init; } = Array.Empty<ModRoute>();

    /// <summary>Optional transport snapshot (BPM and meter) restored on load.</summary>
    public PresetTransport? Transport { get; init; }

    /// <summary>Optional controller mapping profile name associated with this show.</summary>
    public string? MappingProfile { get; init; }
}

/// <summary>One bank slot inside a multi-bank <see cref="ScenePreset"/>.</summary>
public sealed record PresetBank(
    string Id,
    string Title,
    SceneGraph Graph,
    IReadOnlyList<ModSource>? Sources = null,
    IReadOnlyList<ModRoute>? Routes = null);

/// <summary>Transport settings stored in a <see cref="ScenePreset"/>.</summary>
public sealed record PresetTransport(double Bpm = 120.0, int BeatsPerBar = 4);

/// <summary>
/// A preset the engine can never load. Thrown on the scene-build path only, so the caller keeps the previous
/// scene rendering instead of failing a frame.
/// </summary>
public sealed class ScenePresetException : Exception
{
    public ScenePresetException(string message) : base(message)
    {
    }

    public ScenePresetException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
