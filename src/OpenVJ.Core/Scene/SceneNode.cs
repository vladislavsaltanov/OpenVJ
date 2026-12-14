using System.Collections.Frozen;
using System.Collections.Immutable;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Core.Scene;

/// <summary>
/// One node of a scene. <see cref="InstanceId"/> is unique inside a bank and is also the address modulation
/// targets (<c>"{instanceId}/{paramId}"</c>, spec §7.3), so two nodes may run the same effect without sharing
/// parameter state. <see cref="EffectId"/> names the catalog entry, or the capture id for a source node.
/// </summary>
public sealed record SceneNode(
    string InstanceId,
    NodeKind Kind,
    string EffectId,
    bool Enabled,
    IReadOnlyDictionary<string, ParamValue> Params,
    CanvasPosition? Position = null,
    IReadOnlyDictionary<string, string>? Assets = null,
    IReadOnlyList<string>? ExposedParams = null,
    IReadOnlyDictionary<string, GradientValue>? Gradients = null,
    CustomNodeData? Custom = null)
{
    /// <summary>
    /// Shared empty override map: a node without parameter overrides never allocates a dictionary, and a
    /// deserialized node that omits <c>params</c> can point at it instead of null.
    /// </summary>
    public static IReadOnlyDictionary<string, ParamValue> EmptyParams { get; } =
        FrozenDictionary<string, ParamValue>.Empty;

    /// <summary>Shared empty asset map: a node without external file bindings never allocates a dictionary.</summary>
    public static IReadOnlyDictionary<string, string> EmptyAssets { get; } =
        FrozenDictionary<string, string>.Empty;

    /// <summary>Shared empty exposed parameter list so unpinned nodes allocate nothing.</summary>
    public static IReadOnlyList<string> EmptyExposedParams { get; } =
        ImmutableArray<string>.Empty;

    /// <summary>Shared empty gradient override map so nodes without gradient params allocate nothing.</summary>
    public static IReadOnlyDictionary<string, GradientValue> EmptyGradients { get; } =
        FrozenDictionary<string, GradientValue>.Empty;

    /// <summary>[Query] Non-empty asset path bound to <paramref name="paramId"/>, or null when unset.</summary>
    public string? AssetOf(string paramId)
    {
        if (Assets is null || !Assets.TryGetValue(paramId, out string? value) || string.IsNullOrWhiteSpace(value))
            return null;

        return value;
    }

    /// <summary>
    /// [Query] Returns a node whose <see cref="Params"/>, <see cref="Assets"/>, and <see cref="ExposedParams"/> are
    /// backed by immutable collections so caller mutations cannot leak into a <see cref="SceneGraph"/>.
    /// </summary>
    internal SceneNode Freeze()
    {
        IReadOnlyDictionary<string, ParamValue> frozenParams = FreezeParams(Params);
        IReadOnlyDictionary<string, string>? frozenAssets = FreezeAssets(Assets);
        IReadOnlyList<string> frozenExposed = FreezeExposedParams(ExposedParams);
        IReadOnlyDictionary<string, GradientValue>? frozenGradients = FreezeGradients(Gradients);
        CustomNodeData? frozenCustom = Custom?.Freeze();
        if (ReferenceEquals(frozenParams, Params)
            && ReferenceEquals(frozenAssets, Assets)
            && ReferenceEquals(frozenExposed, ExposedParams)
            && ReferenceEquals(frozenGradients, Gradients)
            && ReferenceEquals(frozenCustom, Custom))
        {
            return this;
        }

        return this with
        {
            Params = frozenParams,
            Assets = frozenAssets,
            ExposedParams = frozenExposed,
            Gradients = frozenGradients,
            Custom = frozenCustom,
        };
    }

    private static IReadOnlyDictionary<string, ParamValue> FreezeParams(IReadOnlyDictionary<string, ParamValue>? source)
    {
        if (source is null || source.Count == 0)
            return EmptyParams;
        if (source is FrozenDictionary<string, ParamValue>)
            return source;

        return source.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static IReadOnlyDictionary<string, string>? FreezeAssets(IReadOnlyDictionary<string, string>? source)
    {
        if (source is null)
            return null;
        if (source.Count == 0)
            return EmptyAssets;
        if (source is FrozenDictionary<string, string>)
            return source;

        return source.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static IReadOnlyList<string> FreezeExposedParams(IReadOnlyList<string>? source)
    {
        if (source is null || source.Count == 0)
            return EmptyExposedParams;
        if (source is ImmutableArray<string> existing)
        {
            bool clean = true;
            for (int i = 0; i < existing.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(existing[i]))
                {
                    clean = false;
                    break;
                }
            }
            if (clean)
                return source;
        }

        HashSet<string> seen = new(source.Count, StringComparer.Ordinal);
        List<string> unique = new(source.Count);
        for (int i = 0; i < source.Count; i++)
        {
            string entry = source[i];
            if (!string.IsNullOrWhiteSpace(entry) && seen.Add(entry))
                unique.Add(entry);
        }

        return unique.Count == 0 ? EmptyExposedParams : unique.ToImmutableArray();
    }

    private static IReadOnlyDictionary<string, GradientValue>? FreezeGradients(IReadOnlyDictionary<string, GradientValue>? source)
    {
        if (source is null)
            return null;
        if (source.Count == 0)
            return EmptyGradients;
        if (source is FrozenDictionary<string, GradientValue>)
            return source;

        return source.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
