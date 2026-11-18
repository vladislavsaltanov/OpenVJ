namespace OpenVJ.Core.Capture;

/// <summary>
/// [Query] What a source actually delivers after negotiation: a short HUD label, the negotiated frame
/// size and rate. Size is the source's own geometry, never the viewport's.
/// </summary>
public readonly record struct SourceInfo(string Label, int Width, int Height, double Fps);
