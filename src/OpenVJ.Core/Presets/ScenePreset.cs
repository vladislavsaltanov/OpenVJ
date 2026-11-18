using OpenVJ.Core.Scene;

namespace OpenVJ.Core.Presets;

/// <summary>
/// A bank slot's saved scene (spec §14). <see cref="SchemaId"/> pins the wire contract: the UI and the
/// Phase-2 tools read the JSON by key name, so the document is versioned separately from the binary ABI.
/// </summary>
public sealed class ScenePreset
{
    /// <summary>Wire schema of this build; the numeric part is <see cref="CurrentSchemaVersion"/>.</summary>
    public const string SchemaId = "scene/2";

    /// <summary>Only <c>schemaVersion</c> this build reads and writes.</summary>
    public const int CurrentSchemaVersion = 2;

    /// <summary>Stable bank id; also the file stem the UI saves under.</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>User-facing name (may be Cyrillic); never used for lookup.</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>Document version copied into the JSON; anything but <see cref="CurrentSchemaVersion"/> is refused.</summary>
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>Validated DAG; a bank slot may hold <see cref="SceneGraph.Empty"/>.</summary>
    public SceneGraph Graph { get; init; } = SceneGraph.Empty;
}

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
