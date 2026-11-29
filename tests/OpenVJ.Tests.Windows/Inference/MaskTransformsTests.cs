using OpenVJ.Inference;
using Xunit;

namespace OpenVJ.Tests.Inference;

/// <summary>
/// Tensor-boundary checks (step-4 §4): both transforms are pure, so the layout and the clamping are provable
/// without the native runtime — these tests never create an ONNX Runtime session.
/// </summary>
public sealed class MaskTransformsTests
{
    [Fact]
    public void ToNchw_KnownPatch_IsPlanarRgbScaledToOne()
    {
        // 2x2 pixels, row-major: red, green / blue, white.
        byte[] rgb =
        [
            255, 0, 0, 0, 255, 0,
            0, 0, 255, 255, 255, 255,
        ];

        float[] nchw = MaskTransforms.ToNchw(rgb, 2);

        Assert.Equal(12, nchw.Length);
        Assert.Equal(new[] { 1f, 0f, 0f, 1f }, nchw[0..4]); // R plane, pixel order kept
        Assert.Equal(new[] { 0f, 1f, 0f, 1f }, nchw[4..8]); // G plane
        Assert.Equal(new[] { 0f, 0f, 1f, 1f }, nchw[8..12]); // B plane
    }

    [Fact]
    public void ToNchw_DividesEveryChannelBy255()
    {
        // 2x2 mid-grey: every one of the 12 values must be 128/255, in whichever plane it lands.
        byte[] rgb = [128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128];

        float[] nchw = MaskTransforms.ToNchw(rgb, 2);

        Assert.All(nchw, value => Assert.Equal(128d / 255d, value, 6));
    }

    [Fact]
    public void ToMaskBytes_ClampsRoundsAndFoldsNaN()
    {
        float[] logits = [-0.5f, 0f, 0.5f, 1f, 1.7f, float.NaN];
        byte[] r8 = new byte[logits.Length];

        MaskTransforms.ToMaskBytes(logits, r8);

        Assert.Equal(new byte[] { 0, 0, 128, 255, 255, 0 }, r8);
    }
}
