using Microsoft.ML.OnnxRuntime;

namespace OpenVJ.Inference;

public enum MaskModelKind
{
    SingleMask,
    Rvm,
}

/// <summary>Detected tensor contract for either stateless single-mask models or recurrent RVM.</summary>
internal sealed record ModelContract(
    MaskModelKind Kind,
    string ImageInputName,
    string AlphaOutputName)
{
    internal static readonly string[] RvmInputNames = ["src", "r1i", "r2i", "r3i", "r4i", "downsample_ratio"];
    internal static readonly string[] RvmOutputNames = ["pha", "r1o", "r2o", "r3o", "r4o"];

    /// <summary>[Query] Inspects ORT metadata to classify RVM vs single-input stand-in models.</summary>
    public static ModelContract Detect(InferenceSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        IReadOnlyDictionary<string, NodeMetadata> inputs = session.InputMetadata;
        IReadOnlyDictionary<string, NodeMetadata> outputs = session.OutputMetadata;

        bool hasRvmInputs = inputs.ContainsKey("src")
            && inputs.ContainsKey("r1i")
            && inputs.ContainsKey("r2i")
            && inputs.ContainsKey("r3i")
            && inputs.ContainsKey("r4i")
            && inputs.ContainsKey("downsample_ratio");

        bool hasRvmOutputs = outputs.ContainsKey("pha")
            && outputs.ContainsKey("r1o")
            && outputs.ContainsKey("r2o")
            && outputs.ContainsKey("r3o")
            && outputs.ContainsKey("r4o");

        if (hasRvmInputs && hasRvmOutputs)
            return new ModelContract(MaskModelKind.Rvm, "src", "pha");

        return new ModelContract(
            MaskModelKind.SingleMask,
            inputs.Keys.First(),
            outputs.Keys.First());
    }
}
