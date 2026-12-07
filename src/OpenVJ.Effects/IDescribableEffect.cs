using OpenVJ.Plugin.Contract;

namespace OpenVJ.Effects;

/// <summary>
/// Internal seam the description table writes through. Implementations attach text <em>in place</em> instead of
/// being wrapped, so a decorated declaration keeps its concrete type: tests and callers cast catalog entries to
/// <see cref="SkSlEffect"/> for <c>Passes</c>, <c>SkSl</c> and history checks.
/// </summary>
internal interface IDescribableEffect
{
    /// <summary>[Command] Attaches the summary and the per-parameter texts this declaration was validated against.</summary>
    void ApplyDescription(string summary, IReadOnlyDictionary<string, string> paramTexts);
}

/// <summary>Shared re-declaration helper: text never touches the uniform layout, ids, order or ranges.</summary>
internal static class EffectDescriptionWriter
{
    /// <summary>[Query] The same declarations with <see cref="EffectParam.Description"/> filled where a text exists.</summary>
    public static IReadOnlyList<EffectParam> Describe(
        IReadOnlyList<EffectParam> parameters, IReadOnlyDictionary<string, string> paramTexts)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(paramTexts);

        EffectParam[] described = new EffectParam[parameters.Count];
        for (int i = 0; i < parameters.Count; i++)
        {
            EffectParam parameter = parameters[i];
            described[i] = paramTexts.TryGetValue(parameter.Id, out string? text)
                ? parameter with { Description = text }
                : parameter;
        }

        return described;
    }
}
