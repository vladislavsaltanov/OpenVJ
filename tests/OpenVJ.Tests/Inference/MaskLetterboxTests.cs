using OpenVJ.Core.Inference;
using Xunit;

namespace OpenVJ.Tests.Inference;

public sealed class MaskLetterboxTests
{
    [Fact]
    public void ComputeContentRect_MatchesAspectRatiosForSquareLandscapeAndPortrait()
    {
        MaskContentRect square = MaskLetterbox.ComputeContentRect(720, 720, 256);
        Assert.Equal(new MaskContentRect(0, 0, 256, 256), square);

        MaskContentRect landscape = MaskLetterbox.ComputeContentRect(1280, 720, 256);
        Assert.Equal(new MaskContentRect(0, 56, 256, 144), landscape);

        MaskContentRect portrait = MaskLetterbox.ComputeContentRect(720, 1280, 256);
        Assert.Equal(new MaskContentRect(56, 0, 144, 256), portrait);
    }

    [Fact]
    public void ComputeContentRect_DegradesNonPositiveSourceSizeToFullSquare()
    {
        Assert.Equal(new MaskContentRect(0, 0, 256, 256), MaskLetterbox.ComputeContentRect(0, 0, 256));
        Assert.Equal(new MaskContentRect(0, 0, 256, 256), MaskLetterbox.ComputeContentRect(-10, 720, 256));
    }
}
