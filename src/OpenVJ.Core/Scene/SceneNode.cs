using System.Collections.ObjectModel;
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
    IReadOnlyDictionary<string, string>? Assets = null)
{
    /// <summary>
    /// Shared empty override map: a node without parameter overrides never allocates a dictionary, and a
    /// deserialized node that omits <c>params</c> can point at it instead of null.
    /// </summary>
    public static IReadOnlyDictionary<string, ParamValue> EmptyParams { get; } =
        new ReadOnlyDictionary<string, ParamValue>(new Dictionary<string, ParamValue>(0));

    /// <summary>Shared empty asset map: a node without external file bindings never allocates a dictionary.</summary>
    public static IReadOnlyDictionary<string, string> EmptyAssets { get; } =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(0));

    /// <summary>[Query] Non-empty asset path bound to <paramref name="paramId"/>, or null when unset.</summary>
    public string? AssetOf(string paramId)
    {
        if (Assets is null || !Assets.TryGetValue(paramId, out string? value) || string.IsNullOrWhiteSpace(value))
            return null;

        return value;
    }
}
