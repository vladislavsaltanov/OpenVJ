namespace OpenVJ.Platform.Contract;

/// <summary>
/// CPU-decoded image ready for a one-shot render-thread GPU upload: tightly packed premultiplied RGBA8888
/// with EXIF orientation baked in and longest edge clamped to <c>maxSide</c>.
/// </summary>
public readonly record struct DecodedImage(int Width, int Height, byte[] PremulRgba);

/// <summary>
/// Off-thread asset image decoder (PNG, JPG, WebP) so UI and render threads never touch disk or codec work.
/// </summary>
public interface IAssetDecoder
{
    /// <summary>[Query] Decodes an image file off-thread into premultiplied RGBA8888 bounded by <paramref name="maxSide"/>.</summary>
    Task<DecodedImage> DecodeImageAsync(string path, int maxSide, CancellationToken cancellation);
}
