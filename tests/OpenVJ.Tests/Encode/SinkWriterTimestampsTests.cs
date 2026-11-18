using OpenVJ.Platform.Win.Encode;
using Xunit;

namespace OpenVJ.Tests.Encode;

/// <summary>
/// Timestamp contract of the H.264 sink writer (spec §10.2 gate 3): Media Foundation samples carry REFERENCE_TIME
/// values (100 ns units), so a cadence that does not divide 10 MHz must round per frame instead of accumulating a
/// truncated step. The encoder itself needs a D3D11 device, so it stays out of the headless suite.
/// </summary>
public sealed class SinkWriterTimestampsTests
{
    private const long OneSecondHns = 10_000_000;

    [Fact]
    public void TimestampHns_FirstFrame_IsZero()
        => Assert.Equal(0L, MfH264SinkWriter.TimestampHns(0, 60));

    [Fact]
    public void TimestampHns_SixtyFramesAtSixtyFps_IsExactlyOneSecond()
        => Assert.Equal(OneSecondHns, MfH264SinkWriter.TimestampHns(60, 60));

    [Fact]
    public void TimestampHns_ThirtyFpsSteps_StayStrictlyIncreasing()
    {
        Assert.Equal(333_333L, MfH264SinkWriter.TimestampHns(1, 30));

        long previous = MfH264SinkWriter.TimestampHns(0, 30);
        for (long frame = 1; frame <= 120; frame++)
        {
            long current = MfH264SinkWriter.TimestampHns(frame, 30);
            Assert.True(current > previous, $"frame {frame} did not advance: {current} <= {previous}");
            previous = current;
        }

        // Rounding per frame rather than per step: 30 frames at 30 fps is one second, while a truncated
        // 333_333 step would land 10 hns short of it.
        Assert.Equal(OneSecondHns, MfH264SinkWriter.TimestampHns(30, 30));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-60)]
    public void TimestampHns_NonPositiveFps_Throws(int fps)
        => Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            MfH264SinkWriter.TimestampHns(1, fps);
        });

    [Fact]
    public void TimestampHns_NegativeFrameIndex_Throws()
        => Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            MfH264SinkWriter.TimestampHns(-1, 60);
        });
}
