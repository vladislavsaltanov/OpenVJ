using OpenVJ.Platform.Contract;
using SkiaSharp;

namespace OpenVJ.Platform.Win.Capture;

/// <summary>
/// CPU Skia image decoder (PNG, JPG, WebP) enforcing EXIF orientation, longest-edge clamp and premultiplied RGBA8888
/// off both the UI thread and render thread (spec §2.3 / Track 3).
/// </summary>
public sealed class WindowsAssetDecoder : IAssetDecoder
{
    public const int DefaultMaxSide = 4096;

    /// <summary>[Query] Decodes an image file on the thread pool with EXIF orientation and max-side clamping.</summary>
    public Task<DecodedImage> DecodeImageAsync(string path, int maxSide, CancellationToken cancellation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (maxSide <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxSide), maxSide, "Max texture side must be positive.");
        if (!File.Exists(path))
            throw new FileNotFoundException($"Image asset not found: {path}", path);

        cancellation.ThrowIfCancellationRequested();
        return Task.Run(() => DecodeImage(path, maxSide, cancellation), cancellation);
    }

    /// <summary>[Query] Synchronous CPU decode helper shared by async runtime loads and unit tests.</summary>
    internal static DecodedImage DecodeImage(string path, int maxSide = DefaultMaxSide, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (maxSide <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxSide), maxSide, "Max texture side must be positive.");
        if (!File.Exists(path))
            throw new FileNotFoundException($"Image asset not found: {path}", path);

        cancellation.ThrowIfCancellationRequested();

        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using SKCodec? codec = SKCodec.Create(stream);
        if (codec is null)
            throw new InvalidDataException($"Unsupported or corrupt image file: {path}");

        SKImageInfo srcInfo = codec.Info;
        if (srcInfo.Width <= 0 || srcInfo.Height <= 0)
            throw new InvalidDataException($"Image has invalid dimensions ({srcInfo.Width}x{srcInfo.Height}): {path}");

        SKEncodedOrigin origin = codec.EncodedOrigin;
        int decodeW = srcInfo.Width;
        int decodeH = srcInfo.Height;
        if (Math.Max(srcInfo.Width, srcInfo.Height) > maxSide)
        {
            float codecScale = maxSide / (float)Math.Max(srcInfo.Width, srcInfo.Height);
            SKSizeI suggested = codec.GetScaledDimensions(codecScale);
            if (suggested.Width > 0 && suggested.Height > 0)
            {
                decodeW = suggested.Width;
                decodeH = suggested.Height;
            }
        }

        cancellation.ThrowIfCancellationRequested();

        SKImageInfo decodeInfo = new(decodeW, decodeH, SKColorType.Rgba8888, SKAlphaType.Premul);
        using SKBitmap? raw = SKBitmap.Decode(codec, decodeInfo);
        if (raw is null || raw.Width <= 0 || raw.Height <= 0)
            throw new InvalidDataException($"Failed to decode pixel data from image: {path}");

        bool swapsAxes = origin is SKEncodedOrigin.LeftTop
            or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom
            or SKEncodedOrigin.LeftBottom;
        int orientedW = swapsAxes ? raw.Height : raw.Width;
        int orientedH = swapsAxes ? raw.Width : raw.Height;

        int outW = orientedW;
        int outH = orientedH;
        if (Math.Max(outW, outH) > maxSide)
        {
            double downscale = maxSide / (double)Math.Max(outW, outH);
            outW = Math.Max(1, (int)Math.Round(outW * downscale));
            outH = Math.Max(1, (int)Math.Round(outH * downscale));
        }

        cancellation.ThrowIfCancellationRequested();

        if (origin == SKEncodedOrigin.TopLeft && outW == raw.Width && outH == raw.Height)
            return new DecodedImage(outW, outH, CopyTightRgba(raw));

        SKImageInfo outInfo = new(outW, outH, SKColorType.Rgba8888, SKAlphaType.Premul);
        using SKBitmap transformed = new(outInfo);
        using SKCanvas canvas = new(transformed);
        canvas.Clear(SKColors.Transparent);

        if (outW != orientedW || outH != orientedH)
            canvas.Scale(outW / (float)orientedW, outH / (float)orientedH);

        ApplyExifTransform(canvas, origin, raw.Width, raw.Height);

        using SKImage rawImage = SKImage.FromBitmap(raw);
        using SKPaint paint = new() { BlendMode = SKBlendMode.Src, IsAntialias = false };
        canvas.DrawImage(rawImage, 0, 0, new SKSamplingOptions(SKFilterMode.Linear), paint);
        canvas.Flush();

        return new DecodedImage(outW, outH, CopyTightRgba(transformed));
    }

    private static void ApplyExifTransform(SKCanvas canvas, SKEncodedOrigin origin, int rawW, int rawH)
    {
        switch (origin)
        {
            case SKEncodedOrigin.TopLeft:
                break;
            case SKEncodedOrigin.TopRight:
                canvas.Translate(rawW, 0);
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.BottomRight:
                canvas.Translate(rawW, rawH);
                canvas.Scale(-1, -1);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Translate(0, rawH);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftTop:
                canvas.Scale(-1, 1);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightTop:
                canvas.Translate(rawH, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom:
                canvas.Translate(rawH, rawW);
                canvas.Scale(1, -1);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, rawW);
                canvas.RotateDegrees(270);
                break;
        }
    }

    private static byte[] CopyTightRgba(SKBitmap bitmap)
    {
        int rowBytes = checked(bitmap.Width * 4);
        int totalBytes = checked(rowBytes * bitmap.Height);
        ReadOnlySpan<byte> src = bitmap.GetPixelSpan();
        if (bitmap.RowBytes == rowBytes && src.Length >= totalBytes)
            return src[..totalBytes].ToArray();

        byte[] dst = new byte[totalBytes];
        for (int y = 0; y < bitmap.Height; y++)
            src.Slice(y * bitmap.RowBytes, rowBytes).CopyTo(dst.AsSpan(y * rowBytes, rowBytes));
        return dst;
    }
}
