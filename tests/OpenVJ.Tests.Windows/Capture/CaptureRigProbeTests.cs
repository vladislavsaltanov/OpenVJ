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
}
