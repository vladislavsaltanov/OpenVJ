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
        {
            // Both clamps are inverted comparisons on purpose: NaN (a broken model output) lands on 0 instead of
            // slipping through a 0..1 range check and truncating to an arbitrary byte.
            float value = logits[i];
            value = value > 1f ? 1f : value;
            value = value >= 0f ? value : 0f;

            r8[i] = (byte)MathF.Round(value * 255f, MidpointRounding.AwayFromZero);
        }
    }

    private static int CheckedPixels(int size)
    {
        if (size <= 0)
            throw new ArgumentOutOfRangeException(nameof(size), size, "The model input size must be positive.");

        return size * size;
    }
}
