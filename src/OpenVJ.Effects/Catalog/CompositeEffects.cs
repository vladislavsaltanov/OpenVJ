using OpenVJ.Plugin.Contract;

namespace OpenVJ.Effects.Catalog;

/// <summary>
/// Composite pack (spec §7.4/§7.5): <c>core.merge</c> is a graph operator, not a shader. It is declared so the
/// settings popover and the catalog can describe its params while the scheduler executes it — the scheduler
/// owns the two-to-four input ports, so a merge cannot be stacked as an ordinary pass.
/// </summary>
public static class CompositeEffects
{
    /// <summary>
    /// [Query] Declarations only: nothing compiles here; <see cref="MergeEffect"/> produces no GPU work at all.
    /// </summary>
    public static IReadOnlyList<IEffect> CreateAll(IEffectHost host)
    {
        ArgumentNullException.ThrowIfNull(host);

        return [new MergeEffect()];
    }
}

/// <summary>
/// Metadata-only <c>core.merge</c>: blend mode, opacity and input order live on the node, and
/// <see cref="IEffect.Create"/> never returns an instance — the scheduler draws the blend itself.
/// </summary>
internal sealed class MergeEffect : IEffect
{
    public string Id => "core.merge";

    public string Title => "Объединение";

    public EffectCategory Category => EffectCategory.Composite;

    /// <summary>Param order matches <see cref="BlendMode"/>: 0..6 blend modes, then opacity and input swap.</summary>
    public IReadOnlyList<EffectParam> Params { get; } =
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
