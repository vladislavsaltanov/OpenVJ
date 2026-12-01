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
    /// [Query] Declarations only, 41 entries: glitch 8, stylize 15 (MVP 5 + Stage-2 foundation 3 + spatial 5 +
    /// Track-2 edge/invert 2), generators 8 (<c>gen.plasma</c> keeps its hand-written effect), feedback 5,
    /// mask/key 4, and the metadata-only <c>core.merge</c>. Nothing compiles here — <paramref name="host"/> is
    /// forwarded so each pack keeps the same factory shape.
    /// </summary>
    public static IReadOnlyList<IEffect> CreateAll(IEffectHost host)
    {
        ArgumentNullException.ThrowIfNull(host);

        return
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
            .. CompositeEffects.CreateAll(host),
        ];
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
            if (effect.Category == EffectCategory.Composite)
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
