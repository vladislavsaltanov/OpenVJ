using OpenVJ.Core.Inference;
using OpenVJ.Inference;
using Xunit;

namespace OpenVJ.Tests.Windows.Inference;

public sealed class OrtMaskSourceRvmTests
{
    private const int BoxSize = 256;

    [Fact]
    public async Task RvmModel_RunsParityVerifiedCpuAndDirectMl_AndResetStateProducesIdenticalFrame0()
    {
        ResolvedMaskModel? resolved = MaskModelLocator.Resolve(
            baseDirectory: AppContext.BaseDirectory,
            userCacheDirectory: MaskModelLocator.DefaultUserCacheDirectory);

        if (resolved is null || resolved.IsStandIn)
            return; // Heavy RVM weights are excluded from git; ci runners without cached weights skip cleanly.

        ParityVerdict dmlParity = EpBenchmark.VerifyParity(
            resolved.ModelPath, resolved.InputSize, resolved.DownsampleRatio, MachineProfile.DmlProvider);
        Assert.True(dmlParity.Passed, $"DirectML vs CPU parity failed: {dmlParity.Reason}");

        // Verify ResetState produces clean initial state matching fresh session frame 0 output on real RVM.
        byte[] frameRgb = BuildRgbFromRichPattern(BoxSize);

        await using OrtMaskSource freshSource = new(
            resolved.ModelPath,
            resolved.InputSize,
            forcedProvider: MachineProfile.CpuProvider,
            modelId: resolved.ModelId,
            downsampleRatio: resolved.DownsampleRatio);
        await freshSource.StartAsync(CancellationToken.None);

        PersonMask baselineMask = await InferOneAsync(freshSource, frameRgb, frameIndex: 1, 1280, 720);
        Assert.Equal(256, baselineMask.Width);
        Assert.Equal(144, baselineMask.Height);

        // Warm several shifted frames to populate r1..r4 memory, then ResetState() and infer the identical frame.
        byte[] shiftedRgb = BuildRgbFromRichPattern(BoxSize, frameOffset: 2);
        await InferOneAsync(freshSource, shiftedRgb, frameIndex: 2, 1280, 720);
        await InferOneAsync(freshSource, shiftedRgb, frameIndex: 3, 1280, 720);

        freshSource.ResetState();
        PersonMask postResetMask = await InferOneAsync(freshSource, frameRgb, frameIndex: 4, 1280, 720);

        Assert.Equal(baselineMask.Width, postResetMask.Width);
        Assert.Equal(baselineMask.Height, postResetMask.Height);
        int maxDiff = 0;
        for (int i = 0; i < baselineMask.R8.Length; i++)
            maxDiff = Math.Max(maxDiff, Math.Abs(baselineMask.R8[i] - postResetMask.R8[i]));
        Assert.True(maxDiff <= 1, $"Post-reset RVM output drifted from frame 0: maxDiff={maxDiff}");
    }

    [Fact]
    public async Task StandInModel_LoadsWithoutError_AndSupportsResetState()
    {
        string standIn = Path.Combine(AppContext.BaseDirectory, MaskModelLocator.DefaultStandInRelativePath);
        Assert.True(File.Exists(standIn), $"Missing copied stand-in model at {standIn}");

        await using OrtMaskSource source = new(standIn, 256, forcedProvider: MachineProfile.CpuProvider);
        await source.StartAsync(CancellationToken.None);

        byte[] rgb = new byte[256 * 256 * 3];
        source.ResetState();
        PersonMask mask = await InferOneAsync(source, rgb, frameIndex: 1, 720, 1280);
        Assert.Equal(144, mask.Width);
        Assert.Equal(256, mask.Height);
    }

    private static byte[] BuildRgbFromRichPattern(int size, int frameOffset = 0)
    {
        float[] nchw = new float[size * size * 3];
        EpBenchmark.FillRichTestPattern(nchw, size, frameOffset);
        byte[] rgb = new byte[size * size * 3];
        int pixels = size * size;
        for (int i = 0; i < pixels; i++)
        {
            rgb[i * 3 + 0] = (byte)MathF.Round(nchw[i] * 255f);
            rgb[i * 3 + 1] = (byte)MathF.Round(nchw[pixels + i] * 255f);
            rgb[i * 3 + 2] = (byte)MathF.Round(nchw[pixels * 2 + i] * 255f);
        }

        return rgb;
    }

    private static async Task<PersonMask> InferOneAsync(OrtMaskSource source, byte[] rgb, long frameIndex, int srcW, int srcH)
    {
        Assert.True(source.TrySubmit(rgb, BoxSize, frameIndex, frameIndex * 0.016, srcW, srcH));
        for (int spin = 0; spin < 500; spin++)
        {
            if (source.TryAcquireLatestMask(out PersonMask mask) && mask.FrameIndex == frameIndex)
                return mask;
            await Task.Delay(5);
        }

        throw new TimeoutException($"Mask inference timed out for frame {frameIndex}.");
    }
}
