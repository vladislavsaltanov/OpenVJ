using Microsoft.ML.OnnxRuntime;

namespace OpenVJ.Inference;

/// <summary>
/// Isolated ONNX Runtime execution-provider configuration seam (spec §4.1, §8.3): isolates DirectML
/// sequential/memory-pattern constraints and provides a clean hook for future CoreML FP16 fallback options.
/// </summary>
public static class MaskExecutionProviderFactory
{
    public const string CoreMlProvider = "CoreMLExecutionProvider";

    /// <summary>[Query] Builds configured <see cref="SessionOptions"/> for <paramref name="provider"/>.</summary>
    public static SessionOptions CreateSessionOptions(string? provider, bool allowFp16 = true)
    {
        SessionOptions options = new();
        try
        {
            if (string.IsNullOrEmpty(provider) || string.Equals(provider, MachineProfile.CpuProvider, StringComparison.Ordinal))
                return options;

            if (string.Equals(provider, MachineProfile.DmlProvider, StringComparison.Ordinal))
            {
                // DirectML requires sequential execution and disabled memory patterns with recurrent RVM states.
                options.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
                options.EnableMemoryPattern = false;
                options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
                options.AppendExecutionProvider(provider);
                return options;
            }

            if (string.Equals(provider, CoreMlProvider, StringComparison.Ordinal))
            {
                if (!allowFp16)
                    options.AddSessionConfigEntry("session.coreml.disable_fp16", "1");
                options.AppendExecutionProvider(provider);
                return options;
            }

            options.AppendExecutionProvider(provider);
            return options;
        }
        catch
        {
            options.Dispose();
            throw;
        }
    }
}
