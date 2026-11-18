namespace OpenVJ.Core.Scene;

/// <summary>
/// Where the shell draws a node card, in canvas device-independent pixels. Layout is the shell's business, so the
/// engine only carries the number an author pinned: a scene without positions is laid out by topological rank.
/// </summary>
public readonly record struct CanvasPosition(float X, float Y);
