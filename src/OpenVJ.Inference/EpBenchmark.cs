using Microsoft.ML.OnnxRuntime;
using OpenVJ.Core.Inference;

namespace OpenVJ.Inference;

/// <summary>Result of comparing an execution provider against the CPU baseline across recurrent warmup steps.</summary>
public readonly record struct ParityVerdict(
    bool Passed,
    double MeanAbsError,
    double OutlierFraction,
    string Reason);

/// <summary>
/// First-run execution-provider race (spec §8.3): selects the fastest provider among DirectML and CPU after
/// verifying 3-frame finite output and numerical parity so silent DirectML NaNs or collapsed masks degrade cleanly.
/// </summary>
public static class EpBenchmark
{
    private const int WarmFrames = 5;
    private const int MeasuredFrames = 20;
    private const int ParityFrames = 3;
    private const float MaxMeanAbsError = 0.015f;
    private const float PixelDiffThreshold = 0.08f;
    private const double MaxOutlierFraction = 0.015d;

    private static readonly string[] Candidates =
    [
        MachineProfile.DmlProvider,
        MachineProfile.CpuProvider,
    ];

    /// <summary>[Query] Races candidate EPs over a single-input or default model without caller metadata.</summary>
    public static Task<MaskBackendInfo> SelectAsync(string modelPath, int size, TimeProvider time,
        CancellationToken cancellationToken)
        => SelectAsync(modelPath, size, MachineProfile.DefaultModelId, downsampleRatio: 1.0f, time, cancellationToken);

    /// <summary>
    /// [Query] Races candidate providers using the real model contract, rejecting any EP that fails 3-frame CPU parity.
    /// </summary>
    public static Task<MaskBackendInfo> SelectAsync(
        string modelPath,
        int size,
        string modelId,
        float downsampleRatio,
        TimeProvider time,
        CancellationToken cancellationToken,
        int dmlDeviceId = -1)
        => Task.Run(() => Select(modelPath, size, modelId, downsampleRatio, time, cancellationToken, dmlDeviceId), cancellationToken);

    /// <summary>[Query] Runs a deterministic 3-frame parity and NaN-guard comparison between <paramref name="candidateProvider"/> and CPU.</summary>
    public static ParityVerdict VerifyParity(string modelPath, int size, float downsampleRatio, string candidateProvider, int dmlDeviceId = -1)
    {
        if (string.Equals(candidateProvider, MachineProfile.CpuProvider, StringComparison.Ordinal))
            return new ParityVerdict(true, 0d, 0d, "CPU baseline");

        float[]? cpuAlpha = RunParitySequence(modelPath, size, downsampleRatio, MachineProfile.CpuProvider,
            out bool cpuFinite, out bool cpuSpread);
        if (cpuAlpha is null || !cpuFinite)
            return new ParityVerdict(false, 1d, 1d, "CPU reference produced invalid output");

        float[]? candAlpha = RunParitySequence(modelPath, size, downsampleRatio, candidateProvider,
            out bool candFinite, out bool candSpread, dmlDeviceId);
        if (candAlpha is null || !candFinite)
            return new ParityVerdict(false, 1d, 1d, "non-finite NaN/Inf in alpha or recurrent states");

        if (cpuSpread && !candSpread)
            return new ParityVerdict(false, 1d, 1d, "collapsed zero-variance response");

        double totalAbs = 0;
        int outliers = 0;
        for (int i = 0; i < cpuAlpha.Length; i++)
        {
            float diff = MathF.Abs(candAlpha[i] - cpuAlpha[i]);
            totalAbs += diff;
            if (diff > PixelDiffThreshold)
                outliers++;
        }

        double mae = totalAbs / cpuAlpha.Length;
        double outlierFraction = (double)outliers / cpuAlpha.Length;
        if (mae > MaxMeanAbsError || outlierFraction > MaxOutlierFraction)
        {
            return new ParityVerdict(
                false, mae, outlierFraction,
                $"parity drift mae={mae:F4} (limit {MaxMeanAbsError}), outliers={outlierFraction:P2}");
        }

        return new ParityVerdict(true, mae, outlierFraction, "parity verified");
    }

    private static MaskBackendInfo Select(
        string modelPath,
        int size,
        string modelId,
        float downsampleRatio,
        TimeProvider time,
        CancellationToken cancellationToken,
        int dmlDeviceId)
    {
        List<string> rejected = [];
        string winner = string.Empty;
        double winnerMs = 0;
        bool raced = false;

        foreach (string provider in Candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (!string.Equals(provider, MachineProfile.CpuProvider, StringComparison.Ordinal))
                {
                    ParityVerdict parity = VerifyParity(modelPath, size, downsampleRatio, provider, dmlDeviceId);
                    if (!parity.Passed)
                    {
                        rejected.Add($"{provider} rejected ({parity.Reason})");
                        continue;
                    }
                }

                double milliseconds = Measure(modelPath, size, downsampleRatio, provider, time, dmlDeviceId);
                if (raced && milliseconds >= winnerMs)
                {
                    rejected.Add($"{provider} {milliseconds:F2} ms");
                    continue;
                }

                if (raced)
                    rejected.Add($"{winner} {winnerMs:F2} ms");

                (winner, winnerMs, raced) = (provider, milliseconds, true);
            }
            catch (Exception exception)
            {
                rejected.Add($"{provider} unavailable ({exception.GetType().Name})");
            }
        }

        if (!raced)
            throw new InvalidOperationException($"No ONNX Runtime execution provider could serve '{modelPath}': {string.Join("; ", rejected)}");

        string note = $"model={modelId}; rejected {(rejected.Count == 0 ? "none" : string.Join("; ", rejected))}; {XnnpackNote()}";
        return new MaskBackendInfo(winner, winnerMs, 1000.0 / winnerMs, note);
    }

    private static float[]? RunParitySequence(
        string modelPath,
        int size,
        float downsampleRatio,
        string provider,
        out bool allFinite,
        out bool hasResponse,
        int dmlDeviceId = -1)
    {
        allFinite = false;
        hasResponse = false;

        using SessionOptions options = MaskExecutionProviderFactory.CreateSessionOptions(provider, dmlDeviceId: dmlDeviceId);
        using InferenceSession session = new(modelPath, options);
        using MaskSessionRunner runner = new(session, size, downsampleRatio);

        runner.ResetState();
        ReadOnlySpan<float> lastAlpha = default;
        for (int frame = 0; frame < ParityFrames; frame++)
        {
            FillRichTestPattern(runner.SrcBuffer, size, frame);
            lastAlpha = runner.RunStep(resetState: false);
            if (!runner.AreOutputsFinite())
                return null;
        }

        allFinite = true;
        hasResponse = runner.HasNonZeroResponse();
        return lastAlpha.ToArray();
    }

    /// <summary>Writes a shifting high-contrast person-like silhouette in NCHW [0..1] to excite both RVM alpha &amp; ConvGRU states.</summary>
    internal static void FillRichTestPattern(float[] nchwSrc, int size, int frameOffset)
    {
        int pixels = size * size;
        float centerX = size * (0.45f + 0.04f * frameOffset);
        float headY = size * 0.30f;
        float headR = size * 0.14f;
        float torsoW = size * 0.24f;

        for (int y = 0; y < size; y++)
        {
            float bgBase = 0.08f + 0.18f * (y / (float)Math.Max(1, size - 1));
            for (int x = 0; x < size; x++)
            {
                int idx = y * size + x;
                float dx = x - centerX;
                float dyHead = y - headY;
                bool inHead = (dx * dx + dyHead * dyHead) <= headR * headR;
                bool inTorso = y >= headY && MathF.Abs(dx) <= torsoW * (0.65f + 0.35f * ((y - headY) / Math.Max(1f, size - headY)));

                float r;
                float g;
                float b;
                if (inHead)
                {
                    // Warm lit skin + hair top band
                    r = y < headY - headR * 0.3f ? 0.15f : 0.85f;
                    g = y < headY - headR * 0.3f ? 0.12f : 0.68f;
                    b = y < headY - headR * 0.3f ? 0.10f : 0.56f;
                }
                else if (inTorso)
                {
                    r = 0.20f;
                    g = 0.55f;
                    b = 0.88f;
                }
                else
                {
                    float stripe = ((x / 16 + y / 16) & 1) == 0 ? 0.04f : -0.02f;
                    r = bgBase + stripe;
                    g = bgBase * 0.9f + stripe;
                    b = bgBase * 1.1f + 0.05f;
                }

                nchwSrc[idx] = Math.Clamp(r, 0f, 1f);
                nchwSrc[pixels + idx] = Math.Clamp(g, 0f, 1f);
                nchwSrc[pixels * 2 + idx] = Math.Clamp(b, 0f, 1f);
            }
        }
    }

    private static string XnnpackNote()
    {
        bool listed = OrtEnv.Instance()
            .GetAvailableProviders()
            .Any(name => name.Contains("XNNPACK", StringComparison.OrdinalIgnoreCase));

        return listed
            ? "XNNPACK listed by ORT but not raced"
            : "XNNPACK unavailable on desktop ORT";
    }

    private static double Measure(string modelPath, int size, float downsampleRatio, string provider, TimeProvider time, int dmlDeviceId = -1)
    {
        using SessionOptions options = MaskExecutionProviderFactory.CreateSessionOptions(provider, dmlDeviceId: dmlDeviceId);
        using InferenceSession session = new(modelPath, options);
        using MaskSessionRunner runner = new(session, size, downsampleRatio);

        FillRichTestPattern(runner.SrcBuffer, size, 0);
        for (int i = 0; i < WarmFrames; i++)
            _ = runner.RunStep(resetState: false);

        long started = time.GetTimestamp();
        for (int i = 0; i < MeasuredFrames; i++)
            _ = runner.RunStep(resetState: false);

        double milliseconds = time.GetElapsedTime(started).TotalMilliseconds / MeasuredFrames;
        return milliseconds > 0
            ? milliseconds
            : throw new InvalidOperationException("The timing source reported no elapsed time for 20 runs.");
    }
}
