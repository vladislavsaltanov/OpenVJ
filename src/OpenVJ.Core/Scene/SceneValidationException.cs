namespace OpenVJ.Core.Scene;

/// <summary>
/// A scene that can never compile. Raised at scene-build time (UI thread, between frames), never on the frame
/// path: the scheduler refuses the command and keeps the previous scene rendering.
/// </summary>
public sealed class SceneValidationException : Exception
{
    public SceneValidationException(string message) : base(message) => CyclePath = Array.Empty<string>();

    public SceneValidationException(string message, IReadOnlyList<string> cyclePath) : base(message)
        => CyclePath = cyclePath ?? Array.Empty<string>();

    /// <summary>Instance ids of the offending cycle in edge order; empty unless the failure is a cycle.</summary>
    public IReadOnlyList<string> CyclePath { get; }
}
