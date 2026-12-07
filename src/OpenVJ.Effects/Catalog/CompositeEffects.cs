using OpenVJ.Plugin.Contract;

namespace OpenVJ.Effects.Catalog;

/// <summary>
/// Composite pack (spec §7.4/§7.5): <c>core.merge</c> is a graph operator, not a shader. It is declared so the
/// settings popover and the catalog can describe its params while the scheduler executes it — the scheduler
/// owns the two-to-four input ports, so a merge cannot be stacked as an ordinary pass.
/// </summary>
public static class CompositeEffects
{
    private static readonly string[] MaskChannelLabels = ["Luma", "R", "G", "B", "A"];

    /// <summary>
    /// [Query] Declarations only: <see cref="MergeEffect"/> compiles nothing; <c>fx.masked_blend</c>
    /// compiles on <see cref="SkSlEffect.Create"/>.
    /// </summary>
    public static IReadOnlyList<IEffect> CreateAll(IEffectHost host)
    {
        ArgumentNullException.ThrowIfNull(host);

        return
        [
            new MergeEffect(),

            new SkSlEffect("fx.masked_blend", "Masked Blend", EffectCategory.Composite, MaskedBlendSkSl,
                new EffectParam("maskChannel", ParamType.Enum, "Mask Channel", 0, 0f, 4f, 1f, EnumLabels: MaskChannelLabels),
                new EffectParam("invertMask", ParamType.Toggle, "Invert Mask", false, 0f, 1f, 1f),
                new EffectParam("opacity", ParamType.Float, "Opacity", 1f, 0f, 1f, 0.01f),
                new EffectParam("uResolution", ParamType.Vec2, "Resolution", new ParamValue(1f, 1f), 1f, 16384f, 1f, AutoDriven: true))
                .WithInputs(
                    new EffectInputPort("a", "A", PortFallbackKind.Transparent),
                    new EffectInputPort("b", "B", PortFallbackKind.Transparent),
                    new EffectInputPort("mask", "Mask", PortFallbackKind.Black)),
        ];
    }

    private const string MaskedBlendSkSl = """
        uniform shader srcTex0;
        uniform shader srcTex1;
        uniform shader srcTex2;
        uniform float maskChannel;
        uniform float invertMask;
        uniform float opacity;
        uniform float2 uResolution;

        half4 main(float2 p) {
            float2 res = max(uResolution, float2(1.0));
            float2 q = clamp(p, float2(0.5), max(res - 0.5, float2(0.5)));
            half4 a = srcTex0.eval(q);
            half4 b = srcTex1.eval(q);
            half4 m = srcTex2.eval(q);
            int ch = int(floor(maskChannel + 0.5));
            float factor = dot(float3(m.rgb), float3(0.299, 0.587, 0.114));
            if (ch == 1) factor = float(m.r);
            else if (ch == 2) factor = float(m.g);
            else if (ch == 3) factor = float(m.b);
            else if (ch == 4) factor = float(m.a);
            factor = mix(factor, 1.0 - factor, step(0.5, invertMask));
            factor = clamp(factor * clamp(opacity, 0.0, 1.0), 0.0, 1.0);
            return mix(a, b, half(factor));
        }
        """;
}

/// <summary>
/// Metadata-only <c>core.merge</c>: blend mode, opacity and input order live on the node, and
/// <see cref="IEffect.Create"/> never returns an instance — the scheduler draws the blend itself.
/// </summary>
internal sealed class MergeEffect : IEffect, IDescribableEffect
{
    public string Id => "core.merge";

    public string Title => "Объединение";

    public EffectCategory Category => EffectCategory.Composite;

    /// <summary>One-line explanation; empty until the catalog's description table is applied.</summary>
    public string Description { get; private set; } = string.Empty;

    void IDescribableEffect.ApplyDescription(string summary, IReadOnlyDictionary<string, string> paramTexts)
    {
        Description = summary;
        Params = EffectDescriptionWriter.Describe(Params, paramTexts);
    }

    /// <summary>Param order matches <see cref="BlendMode"/>: 0..6 blend modes, then opacity and input swap.</summary>
    public IReadOnlyList<EffectParam> Params { get; private set; } =
    [
        new EffectParam("blendMode", ParamType.Enum, "Blend Mode", 0, 0f, 6f, 1f),
        new EffectParam("opacity", ParamType.Float, "Opacity", 1f, 0f, 1f),
        new EffectParam("swapInputs", ParamType.Toggle, "Swap Inputs", false, 0f, 1f, 1f),
    ];

    /// <summary>[Command] Never instantiable: the scheduler's merge pass is the only implementation.</summary>
    public IEffectInstance Create(IEffectHost host)
        => throw new NotSupportedException(
            "core.merge is executed by the scheduler: it blends its input ports, it is not a pass effect.");
}
