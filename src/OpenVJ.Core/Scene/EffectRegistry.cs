using OpenVJ.Plugin.Contract;

namespace OpenVJ.Core.Scene;

/// <summary>
/// Catalog lookup by effect id (spec §7.4). Populated once at startup from the effect catalog; the scheduler
/// reads it on scene change only, so the frame path never touches the dictionary comparison of a missing id.
/// </summary>
public sealed class EffectRegistry
{
    private readonly Dictionary<string, IEffect> _byId = new(StringComparer.Ordinal);
    private readonly List<IEffect> _ordered = new();
    private IEffect[] _all = Array.Empty<IEffect>();

    /// <summary>[Query] Registration order, stable: the palette lists effects as the catalog declared them.</summary>
    public IReadOnlyList<IEffect> All => _all;

    /// <summary>[Command] Adds an effect; a duplicate id is a catalog bug, so it throws instead of shadowing.</summary>
    public void Register(IEffect effect)
    {
        ArgumentNullException.ThrowIfNull(effect);
        if (string.IsNullOrEmpty(effect.Id))
            throw new ArgumentException("an effect must declare a non-empty id", nameof(effect));
        if (!_byId.TryAdd(effect.Id, effect))
            throw new ArgumentException($"effect '{effect.Id}' is already registered", nameof(effect));

        _ordered.Add(effect);
        _all = _ordered.ToArray();
    }

    /// <summary>[Query] Resolves an id; false for an effect this build does not ship.</summary>
    public bool TryGet(string effectId, out IEffect effect)
    {
        ArgumentNullException.ThrowIfNull(effectId);
        return _byId.TryGetValue(effectId, out effect!);
    }
}
