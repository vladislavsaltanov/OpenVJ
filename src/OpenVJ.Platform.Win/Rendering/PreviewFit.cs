namespace OpenVJ.Platform.Win.Rendering;

/// <summary>
/// Destination rectangle for one node mini-preview: the source aspect fitted into the thumbnail box and centred,
/// so a 16:9 node in a 128x72 thumbnail shows letterbox bars instead of a squashed picture.
/// </summary>
/// <param name="ScaleX">Horizontal scale from source pixels to thumbnail pixels.</param>
/// <param name="ScaleY">Vertical scale from source pixels to thumbnail pixels (equal to <paramref name="ScaleX"/>).</param>
/// <param name="X">Left offset of the fitted picture inside the thumbnail.</param>
/// <param name="Y">Top offset of the fitted picture inside the thumbnail.</param>
internal readonly record struct PreviewRect(float ScaleX, float ScaleY, float X, float Y);

/// <summary>
/// Pure thumbnail geometry, kept apart from <see cref="SkiaRenderBackend"/> so the letterbox math is pinned by a
/// headless test instead of by a screenshot. Mirrors <c>SkiaRenderBackend.PresentFit</c>, which fits the viewport.
/// </summary>
internal static class PreviewFit
{
    /// <summary>
    /// [Query] Aspect-fit + centre of a <paramref name="sourceWidth"/>x<paramref name="sourceHeight"/> picture in a
    /// <paramref name="targetWidth"/>x<paramref name="targetHeight"/> box. Non-positive sizes collapse to an empty
    /// rectangle instead of throwing: a preview must never take the frame path down.
    /// </summary>
    public static PreviewRect Compute(int sourceWidth, int sourceHeight, int targetWidth, int targetHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || targetWidth <= 0 || targetHeight <= 0)
            return new PreviewRect(0f, 0f, 0f, 0f);

        float scale = MathF.Min((float)targetWidth / sourceWidth, (float)targetHeight / sourceHeight);
        return new PreviewRect(
            scale,
            scale,
            (targetWidth - sourceWidth * scale) * 0.5f,
            (targetHeight - sourceHeight * scale) * 0.5f);
    }
}
