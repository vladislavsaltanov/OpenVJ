using OpenVJ.Platform.Win.Rendering;
using Xunit;

namespace OpenVJ.Tests.Windows.Rendering;

/// <summary>
/// Track 4 thumbnail geometry: the pure aspect-fit + centre helper behind the node mini-previews. Headless by
/// design — the letterbox math must be pinned without a GPU.
/// </summary>
public sealed class PreviewFitTests
{
    [Fact]
    public void SameAspect_FillsTheWholeThumbnail()
    {
        PreviewRect fit = PreviewFit.Compute(1280, 720, 128, 72);

        Assert.Equal(0.1f, fit.ScaleX, 5);
        Assert.Equal(0.1f, fit.ScaleY, 5);
        Assert.Equal(0f, fit.X, 5);
        Assert.Equal(0f, fit.Y, 5);
    }

    [Fact]
    public void WiderSource_LetterboxesTopAndBottom()
    {
        // 2:1 source in a 16:9 box: full width, bars above and below.
        PreviewRect fit = PreviewFit.Compute(2000, 1000, 128, 72);

        Assert.Equal(0.064f, fit.ScaleX, 5);
        Assert.Equal(0.064f, fit.ScaleY, 5);
        Assert.Equal(0f, fit.X, 5);
        Assert.Equal(4f, fit.Y, 5);
    }

    [Fact]
    public void TallerSource_LetterboxesLeftAndRight()
    {
        // 1:2 source in a 16:9 box: full height, bars on both sides.
        PreviewRect fit = PreviewFit.Compute(500, 1000, 128, 72);

        Assert.Equal(0.072f, fit.ScaleX, 5);
        Assert.Equal(0.072f, fit.ScaleY, 5);
        Assert.Equal(46f, fit.X, 5);
        Assert.Equal(0f, fit.Y, 5);
    }

    [Fact]
    public void ScalesAreAlwaysEqual_SoThePictureIsNeverStretched()
    {
        PreviewRect fit = PreviewFit.Compute(1920, 1080, 128, 72);

        Assert.Equal(fit.ScaleX, fit.ScaleY);
        Assert.True(fit.ScaleX > 0f);
    }

    [Theory]
    [InlineData(0, 720, 128, 72)]
    [InlineData(1280, 0, 128, 72)]
    [InlineData(1280, 720, 0, 72)]
    [InlineData(1280, 720, 128, 0)]
    [InlineData(-4, -4, 128, 72)]
    public void DegenerateSizes_CollapseInsteadOfThrowing(int sourceWidth, int sourceHeight, int targetWidth, int targetHeight)
    {
        PreviewRect fit = PreviewFit.Compute(sourceWidth, sourceHeight, targetWidth, targetHeight);

        Assert.Equal(0f, fit.ScaleX);
        Assert.Equal(0f, fit.ScaleY);
        Assert.Equal(0f, fit.X);
        Assert.Equal(0f, fit.Y);
    }
}
