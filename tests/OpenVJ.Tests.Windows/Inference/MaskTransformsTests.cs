using OpenVJ.Core.Inference;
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

    [Fact]
    public void ExtractContentMask_StripsLetterboxPaddingAndClampsNanInsideContent()
    {
        const int boxSize = 8;
        MaskContentRect rect = MaskLetterbox.ComputeContentRect(16, 8, boxSize); // 8x4 centered at PadY=2
        Assert.Equal(new MaskContentRect(0, 2, 8, 4), rect);

        // Fill padding rows with poison values (1.0f and NaN) and active content with exact gradient.
        float[] box = new float[boxSize * boxSize];
        Array.Fill(box, 1.0f);
        for (int y = 0; y < rect.ContentHeight; y++)
        {
            for (int x = 0; x < rect.ContentWidth; x++)
            {
                int idx = (rect.PadY + y) * boxSize + (rect.PadX + x);
                box[idx] = (y == 0 && x == 0) ? float.NaN : 0.5f;
            }
        }

        byte[] r8 = new byte[rect.PixelCount];
        MaskTransforms.ExtractContentMask(box, boxSize, rect, r8);

        Assert.Equal(32, r8.Length);
        Assert.Equal(0, r8[0]); // NaN folds to 0
        for (int i = 1; i < r8.Length; i++)
            Assert.Equal(128, r8[i]);
    }
}
