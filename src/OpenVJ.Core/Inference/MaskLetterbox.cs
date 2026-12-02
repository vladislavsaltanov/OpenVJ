namespace OpenVJ.Core.Inference;

/// <summary>Active content rectangle inside a square letterboxed mask frame (<c>[0..boxSize)</c>).</summary>
public readonly record struct MaskContentRect(int PadX, int PadY, int ContentWidth, int ContentHeight)
{
    public int PixelCount => ContentWidth * ContentHeight;
}

/// <summary>
/// Pure geometry helper shared by the GPU capture surface, worker post-processor, and alignment tests so
/// 16:9 and 9:16 sources preserve aspect ratio through a fixed square neural input shape.
/// </summary>
public static class MaskLetterbox
{
    /// <summary>[Query] Computes centered letterbox bounds inside a <paramref name="boxSize"/> square.</summary>
    public static MaskContentRect ComputeContentRect(int sourceWidth, int sourceHeight, int boxSize)
    {
        if (boxSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(boxSize), boxSize, "Box size must be positive.");

        if (sourceWidth <= 0 || sourceHeight <= 0 || sourceWidth == sourceHeight)
            return new MaskContentRect(0, 0, boxSize, boxSize);

        float scale = Math.Min(boxSize / (float)sourceWidth, boxSize / (float)sourceHeight);
        int contentW = Math.Clamp((int)MathF.Round(sourceWidth * scale), 1, boxSize);
        int contentH = Math.Clamp((int)MathF.Round(sourceHeight * scale), 1, boxSize);
        int padX = (boxSize - contentW) / 2;
        int padY = (boxSize - contentH) / 2;
        return new MaskContentRect(padX, padY, contentW, contentH);
    }
}
