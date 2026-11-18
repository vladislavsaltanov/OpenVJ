using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenVJ.Core.Inference;

namespace OpenVJ.Inference;

/// <summary>
/// First-run execution-provider race (spec §8.3, step-4 §2): the EP is measured on this machine, never
/// hardcoded. Candidates are DirectML, appended by name, and the default CPU EP, selected by appending nothing.
/// </summary>
public static class EpBenchmark
{
    private const int WarmFrames = 5;
    private const int MeasuredFrames = 20;

    // AppendByName=false is the CPU candidate: "CPUExecutionProvider" is an unknown name on the DML build, so
    // CPU means "no append" (step-4 §0).
    private static readonly (string Provider, bool AppendByName)[] Candidates =
    [
        (MachineProfile.DmlProvider, true),
        (MachineProfile.CpuProvider, false),
    ];

    /// <summary>
    /// [Query] Races the candidate providers over the model and returns the fastest, with a note naming the
    /// rejected ones. A candidate that cannot build a session or throws mid-run is recorded unavailable, so a
    /// broken or absent EP costs frame rate, never the start (invariant 8). Throws only when no candidate works.
    /// </summary>
    public static Task<MaskBackendInfo> SelectAsync(string modelPath, int size, TimeProvider time, CancellationToken cancellationToken)
        => Task.Run(() => Select(modelPath, size, time, cancellationToken), cancellationToken);

    private static MaskBackendInfo Select(string modelPath, int size, TimeProvider time, CancellationToken cancellationToken)
    {
        List<string> rejected = [];
        string winner = string.Empty;
        double winnerMs = 0;
        bool raced = false;

        foreach ((string provider, bool appendByName) in Candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                double milliseconds = Measure(modelPath, size, appendByName ? provider : null, time);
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
                // DML runtime load failures, an absent D3D12 device and model/EP compile errors all land here.
                rejected.Add($"{provider} unavailable ({exception.GetType().Name})");
            }
        }

        if (!raced)
            throw new InvalidOperationException($"No ONNX Runtime execution provider could serve '{modelPath}': {string.Join("; ", rejected)}");

        return new MaskBackendInfo(winner, winnerMs, 1000.0 / winnerMs, BuildNote(rejected));
    }

    // The race always rejects at least one candidate (the array holds two), so the note always names a loser.
    // XNNPACK is probed by name only: desktop ORT packages ship no such EP (step-4 §0), so it is never a candidate.
    private static string BuildNote(List<string> rejected)
        => $"rejected {string.Join("; ", rejected)}; {XnnpackNote()}";

    private static string XnnpackNote()
    {
        bool listed = OrtEnv.Instance()
            .GetAvailableProviders()
            .Any(name => name.Contains("XNNPACK", StringComparison.OrdinalIgnoreCase));

        return listed
            ? "XNNPACK listed by ORT but not raced (desktop packages ship no XNNPACK EP)"
            : "XNNPACK unavailable on desktop ORT";
    }

    // [Query] Milliseconds per frame for one candidate: 5 warm runs hide graph compile and DML shader init, then
    // 20 timed runs. TimeProvider.System is Stopwatch-backed, so the window keeps sub-millisecond resolution and
    // every clock stays on the injectable path (invariant 9).
    private static double Measure(string modelPath, int size, string? appendProvider, TimeProvider time)
    {
        using SessionOptions options = new();
        if (appendProvider is not null)
            options.AppendExecutionProvider(appendProvider);

        using InferenceSession session = new(modelPath, options);

        int pixels = size * size;
        float[] input = new float[pixels * 3];
        // A ramp rather than zeros: some EPs special-case zero input, which would flatter them.
        for (int i = 0; i < input.Length; i++)
            input[i] = (i % 255) * (1f / 255f);

        NamedOnnxValue[] inputs =
        [
            NamedOnnxValue.CreateFromTensor(
                session.InputMetadata.Keys.First(),
                new DenseTensor<float>(input, new[] { 1, 3, size, size })),
        ];
        string[] outputNames = [session.OutputMetadata.Keys.First()];

        for (int i = 0; i < WarmFrames; i++)
            RunOnce(session, inputs, outputNames);

        long started = time.GetTimestamp();
        for (int i = 0; i < MeasuredFrames; i++)
            RunOnce(session, inputs, outputNames);
        double milliseconds = time.GetElapsedTime(started).TotalMilliseconds / MeasuredFrames;

        // A frozen clock reports no elapsed time: treat that as "this candidate cannot be measured" instead of
        // publishing an infinite frame rate.
        return milliseconds > 0
            ? milliseconds
            : throw new InvalidOperationException("The timing source reported no elapsed time for 20 runs.");
    }

    private static void RunOnce(InferenceSession session, NamedOnnxValue[] inputs, string[] outputNames)
    {
        // The output is disposed, not read back: AsTensor<T>() hands out the abstract Tensor<T>, which exposes no
        // Buffer, and a copy here would land in the provider's measured cost.
        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = session.Run(inputs, outputNames);
    }
}
