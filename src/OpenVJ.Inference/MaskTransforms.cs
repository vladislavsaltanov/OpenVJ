using OpenVJ.Core.Inference;

namespace OpenVJ.Inference;

/// <summary>
/// Pure pre/post-processing across the model boundary (step-4 §2): no ORT types in either signature, so the
/// layout and the clamping are hand-checkable and testable without the native runtime.
/// </summary>
public static class MaskTransforms
{
    private const float ByteScale = 1f / 255f;

    /// <summary>[Query] Planar NCHW (RGB, 0..1) copy of a tightly packed RGB frame of <paramref name="size"/>².</summary>
    public static float[] ToNchw(ReadOnlySpan<byte> rgb, int size)
    {
        float[] nchw = new float[CheckedPixels(size) * 3];
        ToNchw(rgb, nchw, size);
        return nchw;
    }

    /// <summary>
    /// [Command] Writes planar NCHW (R plane, then G, then B) into a caller-owned buffer. This overload is the
    /// allocation-free path the worker uses to refill the one long-lived input tensor.
    /// </summary>
    public static void ToNchw(ReadOnlySpan<byte> rgb, Span<float> nchw, int size)
    {
        int pixels = CheckedPixels(size);
        if (rgb.Length < pixels * 3)
            throw new ArgumentException($"An RGB frame of {size}x{size} needs {pixels * 3} bytes.", nameof(rgb));
        if (nchw.Length < pixels * 3)
            throw new ArgumentException($"A {size}x{size} NCHW buffer needs {pixels * 3} floats.", nameof(nchw));

        for (int channel = 0; channel < 3; channel++)
        {
            int plane = channel * pixels;
            for (int pixel = 0; pixel < pixels; pixel++)
                nchw[plane + pixel] = rgb[(pixel * 3) + channel] * ByteScale;
        }
    }

    /// <summary>[Command] Converts sigmoid logits to R8 coverage: clamp to 0..1, scale by 255, round to nearest.</summary>
    public static void ToMaskBytes(ReadOnlySpan<float> logits, Span<byte> r8)
    {
        if (r8.Length < logits.Length)
            throw new ArgumentException($"The R8 target needs {logits.Length} bytes.", nameof(r8));

        for (int i = 0; i < logits.Length; i++)
            r8[i] = QuantizeAlpha(logits[i]);
    }

    /// <summary>
    /// [Command] Extracts the active letterbox region from a square <paramref name="boxSize"/> alpha tensor into
    /// tightly packed <c>rect.ContentWidth x rect.ContentHeight</c> R8 coverage with zero padding bleed.
    /// </summary>
    public static void ExtractContentMask(
        ReadOnlySpan<float> alphaBox,
        int boxSize,
        in MaskContentRect rect,
        Span<byte> r8)
    {
        int boxPixels = CheckedPixels(boxSize);
        if (alphaBox.Length < boxPixels)
            throw new ArgumentException($"A {boxSize}x{boxSize} alpha buffer needs {boxPixels} floats.", nameof(alphaBox));
        if (rect.PadX < 0 || rect.PadY < 0
            || rect.ContentWidth <= 0 || rect.ContentHeight <= 0
            || rect.PadX + rect.ContentWidth > boxSize
            || rect.PadY + rect.ContentHeight > boxSize)
        {
            throw new ArgumentOutOfRangeException(nameof(rect), rect, "Content rect exceeds letterbox bounds.");
        }

        int outPixels = rect.PixelCount;
        if (r8.Length < outPixels)
            throw new ArgumentException($"The cropped R8 target needs {outPixels} bytes.", nameof(r8));

        if (rect.PadX == 0 && rect.PadY == 0 && rect.ContentWidth == boxSize && rect.ContentHeight == boxSize)
        {
            ToMaskBytes(alphaBox[..boxPixels], r8);
            return;
        }

        int dst = 0;
        for (int y = 0; y < rect.ContentHeight; y++)
        {
            int srcRow = (rect.PadY + y) * boxSize + rect.PadX;
            for (int x = 0; x < rect.ContentWidth; x++)
                r8[dst++] = QuantizeAlpha(alphaBox[srcRow + x]);
        }
    }

    private static byte QuantizeAlpha(float value)
    {
        // Both clamps are inverted comparisons on purpose: NaN lands on 0 instead of leaking through to 255.
        value = value > 1f ? 1f : value;
        value = value >= 0f ? value : 0f;
        return (byte)MathF.Round(value * 255f, MidpointRounding.AwayFromZero);
    }

    private static int CheckedPixels(int size)
    {
        if (size <= 0)
            throw new ArgumentOutOfRangeException(nameof(size), size, "The model input size must be positive.");

        return size * size;
    }
}
