using OpenVJ.Platform.Win.Rendering;
using Xunit;

namespace OpenVJ.Tests.Rendering;

/// <summary>
/// Preview presentation math: a program frame whose aspect differs from the window is letterboxed, never stretched
/// to the window (the user-visible half of the fixed-resolution Output bug).
/// </summary>
public sealed class PresentFitTests
{
    [Fact]
    public void PresentFit_LetterboxesAProgramFrameWiderThanTheWindow()
    {
        (float scale, float x, float y) = SkiaRenderBackend.PresentFit(3840, 2160, 1166, 758);

        // 2160p into a 1.54 window: width is the limiting axis, so the frame spans it and bars appear top and bottom.
        Assert.Equal(1166f / 3840f, scale, 5);
        Assert.Equal(0f, x, 5);
        Assert.Equal(51.0625f, y, 3);
        Assert.Equal(758f, 2160f * scale + 2f * y, 2);
    }

    [Fact]
    public void PresentFit_FitsBothAxesInsideTheWindow()
    {
        (float scale, float x, float y) = SkiaRenderBackend.PresentFit(1280, 720, 1166, 758);

        Assert.True(1280 * scale <= 1166.001f);
        Assert.True(720 * scale <= 758.001f);
        Assert.Equal(0f, x, 5);
        Assert.Equal(758f, 720f * scale + 2f * y, 2);
    }

    [Fact]
    public void PresentFit_IdentityWhenTheFrameMatchesTheWindow()
    {
        Assert.Equal((1f, 0f, 0f), SkiaRenderBackend.PresentFit(1166, 758, 1166, 758));
    }
}
