using OpenVJ.Platform.Win.Capture;
using Xunit;

namespace OpenVJ.Tests.Capture;

/// <summary>
/// Headless guard for the capture seam (plan Task 3): probing a path that cannot be decoded is a boolean, not an
/// exception, because an import UI has to keep the camera running when the user points at garbage. The full media
/// path stays in the live harness (OPENVJ_OPEN_FILE / OPENVJ_RENDER_FILE).
/// </summary>
public sealed class CaptureRigProbeTests
{
    [Fact]
    public void ProbeMissingFile_ReturnsFalseWithoutThrowing()
    {
        Assert.False(WindowsCaptureRig.ProbeFileSize("does-not-exist.mp4", out int width, out int height));
        Assert.False(WindowsCaptureRig.ProbeFileSize(string.Empty, out _, out _));
        Assert.Equal(0, width);
        Assert.Equal(0, height);
    }

    [Fact]
    public void ResolveCaptureSize_DefaultsTo1080pAndClampsEvenPendingSize()
    {
        Assert.Equal((1920, 1080), WindowsCaptureRig.ResolveCaptureSize(0, 0));
        Assert.Equal((1920, 1080), WindowsCaptureRig.ResolveCaptureSize(0, 2160));
        Assert.Equal((3840, 2160), WindowsCaptureRig.ResolveCaptureSize(3840, 2160));
        Assert.Equal((1920, 1080), WindowsCaptureRig.ResolveCaptureSize(1921, 1081));
        Assert.Equal((1920, 1080), WindowsCaptureRig.ResolveCaptureSize(8, 0));
        Assert.Equal((7680, 4320), WindowsCaptureRig.ResolveCaptureSize(9999, 9999));
    }

    [Fact]
    public void SelectNv12Mode_PrefersExactThenDownscaleThenLargestNativeMode()
    {
        (int, int)[] modes = [(1280, 720), (1920, 1080), (2560, 1440)];

        Assert.Equal((1920, 1080), MfCameraSource.SelectNv12Mode(modes, 1920, 1080));
        Assert.Equal((1920, 1080), MfCameraSource.SelectNv12Mode(modes, 1600, 900));
        Assert.Equal((2560, 1440), MfCameraSource.SelectNv12Mode(modes, 3000, 2000));
        Assert.Equal((1920, 1080), MfCameraSource.SelectNv12Mode([(1280, 720), (1920, 1080)], 2560, 1440));
        Assert.Equal((1280, 720), MfCameraSource.SelectNv12Mode([(640, 480), (1280, 720)], 1920, 1080));
        Assert.Throws<NoCameraException>(() => MfCameraSource.SelectNv12Mode([], 1920, 1080));
    }
}
