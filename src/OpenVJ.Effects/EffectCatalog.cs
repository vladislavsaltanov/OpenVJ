using OpenVJ.Effects.Catalog;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Effects;

/// <summary>
/// The MVP catalog (spec §7.4): every pack in one declaration list, in the order the UI groups them. Packs stay
/// separate so a scene can register a subset; this aggregate is the single source the app and the tests read.
/// </summary>
public static class EffectCatalog
{
    /// <summary>
    /// [Query] Declarations only, 80 entries: glitch 12, stylize 25 (foundation 6 + spatial 11 +
    /// stylize 8), generators 13 (<c>gen.plasma</c> keeps its hand-written effect), feedback 7,
    /// mask/key 6, math 15 (11 per-operation <c>fx.math_*</c> nodes + remap + 3 channel ops), and composite 2 (<c>core.merge</c> + <c>fx.masked_blend</c>). Every entry carries its
    /// description: <see cref="EffectDescriptions.Apply"/> throws when a declaration or a user parameter has no
    /// text, so a missing explanation fails at startup instead of shipping as an empty tooltip.
    /// </summary>
    public static IReadOnlyList<IEffect> CreateAll(IEffectHost host)
    {
        ArgumentNullException.ThrowIfNull(host);

        IEffect[] effects =
        [
            .. GlitchEffects.CreateAll(host),
            .. StylizeEffects.CreateAll(host),
            .. FoundationEffects.CreateAll(host),
            .. SpatialEffects.CreateAll(host),
            .. GeneratorEffects.CreateAll(host),
            // gen.plasma is the pre-catalog generator: it draws through DrawShader, not the srcTex pass seam,
            // so it is constructed with the host's compiler instead of a declaration.
            new GenPlasmaEffect((source, language, layout) => host.CompileShader(source, language, layout)),
            .. FeedbackEffects.CreateAll(host),
            .. MaskKeyEffects.CreateAll(host),
            .. MathEffects.CreateAll(host),
            new CustomEffect(),
            .. CompositeEffects.CreateAll(host),
        ];

        for (int i = 0; i < effects.Length; i++)
            EffectDescriptions.Apply(effects[i]);

        return effects;
    }

    /// <summary>
    /// [Command] Instantiates and disposes every declaration once so a broken shader is known at startup rather
    /// than when a scene first uses it. Returns the ids that failed; each failure is logged through the host.
    /// </summary>
    public static IReadOnlyList<string> Prewarm(IEffectHost host, IReadOnlyList<IEffect> effects)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(effects);

        List<string> failed = new();
        for (int i = 0; i < effects.Count; i++)
        {
            IEffect effect = effects[i];
            if (string.Equals(effect.Id, "core.merge", StringComparison.Ordinal))
                continue; // core.merge is a graph operator; the scheduler executes it, Create throws by design
            try
            {
                effect.Create(host).Dispose();
            }
            catch (Exception exception)
            {
                host.Log($"effect '{effect.Id}' failed startup prewarm: {exception.Message}");
                failed.Add(effect.Id);
            }
        }

        return failed;
    }
}
