using OpenVJ.Plugin.Contract;

namespace OpenVJ.Core.Capture;

/// <summary>
/// One captured frame, converted to Rgba8 in hardware (spec §5 F1: VideoProcessorBlt), inside the
/// capture pool. No pixel data is ever CPU-visible here (spec §2.3.1).
/// </summary>
public readonly record struct VideoFrame(
    GpuTextureRef Texture,
    nint NativeHandle,
    long FrameIndex,
    double TimestampSeconds,
    ColorMatrix Matrix,
    ColorRange Range,
    int PixelWidth,
    int PixelHeight)
{
    public bool IsValid => Texture.IsValid && PixelWidth > 0 && PixelHeight > 0;
}
