using OpenVJ.Platform.Win.Rendering;
using Xunit;

namespace OpenVJ.Tests.Rendering;

/// <summary>
/// Pins the cutout coverage math (step 4). The mask is smaller than the frame, so the canvas scale must
/// GROW mask pixels: Scale(target/mask) maps the whole mask rect onto the destination. The inverted ratio
/// still renders and still reports healthy metrics — only pixels reveal it, hence this headless guard.
/// </summary>
public sealed class MaskScaleTests
{
    [Fact]
    public void MaskScale_GrowsMaskToCoverTheWholeDestination()
    {
        (float x, float y) = SkiaRenderBackend.MaskScale(256, 256, 1280, 720);

        // A 720p frame needs 5x horizontally and 2.8125x vertically, so the 256-wide rect covers 1280.
        Assert.Equal(5f, x, 3);
        Assert.Equal(2.8125f, y, 3);
        Assert.Equal(1280f, 256 * x, 3);
        Assert.Equal(720f, 256 * y, 3);
    }

    [Fact]
    public void MaskScale_IsNeverBelowOneForASmallerMask()
    {
        (float x, float y) = SkiaRenderBackend.MaskScale(256, 256, 1920, 1080);

        Assert.True(x > 1f, "a mask smaller than the frame must be enlarged, not shrunk");
        Assert.True(y > 1f, "a mask smaller than the frame must be enlarged, not shrunk");
    }

    [Fact]
    public void MaskScale_IdentityWhenSizesMatch()
    {
        Assert.Equal((1f, 1f), SkiaRenderBackend.MaskScale(256, 256, 256, 256));
    }
}
