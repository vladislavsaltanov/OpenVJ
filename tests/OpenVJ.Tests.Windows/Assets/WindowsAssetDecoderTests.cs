using OpenVJ.Platform.Contract;
using OpenVJ.Platform.Win.Capture;
using SkiaSharp;
using Xunit;

namespace OpenVJ.Tests.Windows.Assets;

public sealed class WindowsAssetDecoderTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"openvj_asset_tests_{Guid.NewGuid():N}");

    public WindowsAssetDecoderTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public async Task DecodeImageAsync_TranslucentPng_OutputsPremultipliedRgba8888()
    {
        string path = Path.Combine(_tempDir, "alpha.png");
        // Write unpremultiplied pixel (200, 100, 50, 128) into PNG so codec must premultiply on decode.
        using (SKBitmap bmp = new(new SKImageInfo(8, 8, SKColorType.Rgba8888, SKAlphaType.Unpremul)))
        {
            bmp.Erase(new SKColor(200, 100, 50, 128));
            using SKData encoded = SKImage.FromBitmap(bmp).Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(path, encoded.ToArray());
        }

        WindowsAssetDecoder decoder = new();
        DecodedImage decoded = await decoder.DecodeImageAsync(path, 4096, CancellationToken.None);

        Assert.Equal(8, decoded.Width);
        Assert.Equal(8, decoded.Height);
        Assert.Equal(8 * 8 * 4, decoded.PremulRgba.Length);

        for (int i = 0; i < decoded.PremulRgba.Length; i += 4)
        {
            byte r = decoded.PremulRgba[i + 0];
            byte g = decoded.PremulRgba[i + 1];
            byte b = decoded.PremulRgba[i + 2];
            byte a = decoded.PremulRgba[i + 3];
            Assert.Equal(128, a);
            Assert.True(r <= a && g <= a && b <= a, $"Premul violated: rgba=({r},{g},{b},{a})");
        }
    }

    [Fact]
    public async Task DecodeImageAsync_JpegAndWebp_DecodeToExpectedDimensions()
    {
        WindowsAssetDecoder decoder = new();
        foreach (SKEncodedImageFormat format in new[] { SKEncodedImageFormat.Jpeg, SKEncodedImageFormat.Webp })
        {
            string ext = format == SKEncodedImageFormat.Jpeg ? "jpg" : "webp";
            string path = Path.Combine(_tempDir, $"sample.{ext}");
            using (SKBitmap bmp = new(new SKImageInfo(32, 18, SKColorType.Rgba8888, SKAlphaType.Premul)))
            {
                bmp.Erase(new SKColor(20, 180, 220, 255));
                using SKData encoded = SKImage.FromBitmap(bmp).Encode(format, 95);
                File.WriteAllBytes(path, encoded.ToArray());
            }

            DecodedImage decoded = await decoder.DecodeImageAsync(path, 4096, CancellationToken.None);
            Assert.Equal(32, decoded.Width);
            Assert.Equal(18, decoded.Height);
            Assert.Equal(32 * 18 * 4, decoded.PremulRgba.Length);
        }
    }

    [Fact]
    public async Task DecodeImageAsync_ExifRightTopOrientation_RotatesDimensionsAndPixels()
    {
        string path = Path.Combine(_tempDir, "exif_right_top.jpg");
        // Raw 40x20 image: left half bright red, right half bright blue.
        using SKBitmap raw = new(new SKImageInfo(40, 20, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (SKCanvas canvas = new(raw))
        {
            canvas.Clear(new SKColor(0, 0, 255, 255));
            using SKPaint redPaint = new() { Color = new SKColor(255, 0, 0, 255) };
            canvas.DrawRect(0, 0, 20, 20, redPaint);
        }

        byte[] jpegBytes;
        using (SKData encoded = SKImage.FromBitmap(raw).Encode(SKEncodedImageFormat.Jpeg, 100))
            jpegBytes = encoded.ToArray();

        byte[] jpegWithExif = InjectJpegExifOrientation(jpegBytes, orientation: 6); // RightTop (90 deg CW)
        File.WriteAllBytes(path, jpegWithExif);

        WindowsAssetDecoder decoder = new();
        DecodedImage decoded = await decoder.DecodeImageAsync(path, 4096, CancellationToken.None);

        // RightTop rotates 40x20 into portrait 20x40: raw left (red) becomes top, raw right (blue) becomes bottom.
        Assert.Equal(20, decoded.Width);
        Assert.Equal(40, decoded.Height);

        int topPixelOffset = (5 * decoded.Width + 10) * 4;
        int bottomPixelOffset = (35 * decoded.Width + 10) * 4;
        Assert.True(decoded.PremulRgba[topPixelOffset + 0] > 180 && decoded.PremulRgba[topPixelOffset + 2] < 60,
            $"Top pixel expected red after RightTop rotation, got R={decoded.PremulRgba[topPixelOffset]} B={decoded.PremulRgba[topPixelOffset + 2]}");
        Assert.True(decoded.PremulRgba[bottomPixelOffset + 2] > 180 && decoded.PremulRgba[bottomPixelOffset + 0] < 60,
            $"Bottom pixel expected blue after RightTop rotation, got R={decoded.PremulRgba[bottomPixelOffset]} B={decoded.PremulRgba[bottomPixelOffset + 2]}");
    }

    [Fact]
    public async Task DecodeImageAsync_ExceedingMaxSide_ScalesDownProportionally()
    {
        string path = Path.Combine(_tempDir, "oversize.png");
        using (SKBitmap bmp = new(new SKImageInfo(300, 150, SKColorType.Rgba8888, SKAlphaType.Premul)))
        {
            bmp.Erase(new SKColor(10, 200, 80, 255));
            using SKData encoded = SKImage.FromBitmap(bmp).Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(path, encoded.ToArray());
        }

        WindowsAssetDecoder decoder = new();
        DecodedImage decoded = await decoder.DecodeImageAsync(path, maxSide: 100, CancellationToken.None);

        Assert.Equal(100, decoded.Width);
        Assert.Equal(50, decoded.Height);
    }

    [Fact]
    public async Task DecodeImageAsync_MissingOrCorruptFile_ThrowsClearException()
    {
        WindowsAssetDecoder decoder = new();

        await Assert.ThrowsAsync<FileNotFoundException>(
            () => decoder.DecodeImageAsync(Path.Combine(_tempDir, "missing.png"), 4096, CancellationToken.None));

        string corruptPath = Path.Combine(_tempDir, "corrupt.png");
        File.WriteAllBytes(corruptPath, [0x01, 0x02, 0x03, 0x04, 0x05]);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => decoder.DecodeImageAsync(corruptPath, 4096, CancellationToken.None));
    }

    private static byte[] InjectJpegExifOrientation(byte[] jpeg, ushort orientation)
    {
        // APP1 segment: FF E1 [len BE] "Exif\0\0" + Little-Endian TIFF IFD0 with tag 0x0112 (Orientation).
        byte[] tiffAndExif =
        [
            (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0x00, 0x00,
            (byte)'I', (byte)'I', 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00,
            0x01, 0x00, // 1 directory entry
            0x12, 0x01, // Tag 0x0112 = Orientation
            0x03, 0x00, // Type SHORT (3)
            0x01, 0x00, 0x00, 0x00, // Count = 1
            (byte)(orientation & 0xFF), (byte)(orientation >> 8), 0x00, 0x00, // Value
            0x00, 0x00, 0x00, 0x00, // Next IFD offset = 0
        ];

        int segmentLength = tiffAndExif.Length + 2;
        byte[] output = new byte[jpeg.Length + 4 + tiffAndExif.Length];
        // Keep SOI (FF D8)
        output[0] = jpeg[0];
        output[1] = jpeg[1];
        output[2] = 0xFF;
        output[3] = 0xE1;
        output[4] = (byte)(segmentLength >> 8);
        output[5] = (byte)(segmentLength & 0xFF);
        tiffAndExif.CopyTo(output, 6);
        jpeg.AsSpan(2).CopyTo(output.AsSpan(6 + tiffAndExif.Length));
        return output;
    }
}
