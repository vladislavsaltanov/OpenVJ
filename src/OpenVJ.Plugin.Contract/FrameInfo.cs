namespace OpenVJ.Plugin.Contract;

public readonly record struct FrameInfo(
    int Width,
    int Height,
    double TargetFps,
    ColorMatrix Matrix,
    ColorRange Range);
