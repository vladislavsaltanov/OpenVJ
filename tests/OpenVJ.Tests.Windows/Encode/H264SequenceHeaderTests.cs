using OpenVJ.Platform.Win.Encode;
using Xunit;

namespace OpenVJ.Tests.Encode;

/// <summary>
/// The MPEG-4 sink takes SPS/PPS as an Annex B sequence header; a wrong slice of the first encoded sample makes the
/// muxer reject the track, so the extraction is pinned headless.
/// </summary>
public sealed class H264SequenceHeaderTests
{
    [Fact]
    public void SpsAndPps_AreCopiedWithFourByteStartCodes()
    {
        byte[] sample =
        [
            0, 0, 0, 1, 0x67, 0x42, 0x00, 0x1F, // SPS
            0, 0, 0, 1, 0x68, 0xCE, 0x3C, 0x80, // PPS
            0, 0, 0, 1, 0x65, 0x88, 0x84, 0x00, // IDR slice: not part of the header
        ];

        byte[] header = H264HardwareEncoder.ExtractSpsPps(sample);

        Assert.Equal(sample[..16], header);
    }

    [Fact]
    public void ThreeByteStartCodes_ArePreserved()
    {
        byte[] sample =
        [
            0, 0, 1, 0x67, 0x64, 0x00, 0x28, // SPS
            0, 0, 1, 0x68, 0xEE, 0x3C, 0x80, // PPS
            0, 0, 1, 0x65, 0x88, 0x84,       // IDR slice
        ];

        byte[] header = H264HardwareEncoder.ExtractSpsPps(sample);

        Assert.Equal(sample[..14], header);
    }

    [Fact]
    public void NoParameterSets_ReturnsEmpty()
    {
        byte[] sample = [0, 0, 0, 1, 0x65, 0x88, 0x84, 0x00];
        Assert.Empty(H264HardwareEncoder.ExtractSpsPps(sample));
    }
}
