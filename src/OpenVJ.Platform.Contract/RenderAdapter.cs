namespace OpenVJ.Platform.Contract;

/// <summary>
/// Stable identity of a render adapter across reboots: LUIDs are not stable, the PCI id tuple is.
/// <see cref="Ordinal"/> disambiguates identical cards (ordinal among adapters sharing the same
/// Vendor/Device/SubSystem/Revision/Description signature, in enumeration order).
/// </summary>
public readonly record struct RenderAdapterIdentity(
    uint VendorId, uint DeviceId, uint SubSystemId, uint Revision, string Description, int Ordinal)
{
    /// <summary>[Query] Compact stable text form for settings storage (hex ids + ordinal + description).</summary>
    public override string ToString()
        => $"{VendorId:X4}:{DeviceId:X4}:{SubSystemId:X8}:{Revision:X2}#{Ordinal}:{Description}";

    /// <summary>[Query] Parses <see cref="ToString"/> output; false on any malformed input.</summary>
    public static bool TryParse(string? text, out RenderAdapterIdentity identity)
    {
        identity = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        int hash = text.IndexOf('#');
        int colon = hash < 0 ? -1 : text.IndexOf(':', hash);
        if (hash < 0 || colon < 0)
            return false;

        string signature = text[..hash];
        string ordinalText = text[(hash + 1)..colon];
        string[] parts = signature.Split(':');
        if (parts.Length != 4
            || !uint.TryParse(parts[0], System.Globalization.NumberStyles.HexNumber, null, out uint vendor)
            || !uint.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber, null, out uint device)
            || !uint.TryParse(parts[2], System.Globalization.NumberStyles.HexNumber, null, out uint subSys)
            || !uint.TryParse(parts[3], System.Globalization.NumberStyles.HexNumber, null, out uint revision)
            || !int.TryParse(ordinalText, out int ordinal))
            return false;

        identity = new RenderAdapterIdentity(vendor, device, subSys, revision, text[(colon + 1)..], ordinal);
        return true;
    }
}

/// <summary>One hardware render adapter as enumerated by the platform (software adapters never appear here).</summary>
public sealed record RenderAdapterInfo(
    RenderAdapterIdentity Identity,
    string Name,
    ulong DedicatedVideoMemoryBytes,
    bool HasAttachedOutput,
    int DxgiIndex);

/// <summary>[Query] Pure adapter resolution shared by the shell (settings) and the platform rig (device creation).</summary>
public static class RenderAdapterSelection
{
    /// <summary>
    /// Resolves the adapter to render on: the preferred identity when present in <paramref name="adapters"/>,
    /// otherwise Auto (the first hardware adapter in enumeration order — the pre-setting behavior).
    /// <paramref name="fellBack"/> is true when a non-null preference was not found.
    /// </summary>
    public static RenderAdapterInfo? Resolve(
        IReadOnlyList<RenderAdapterInfo> adapters, RenderAdapterIdentity? preferred, out bool fellBack)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        fellBack = false;
        if (preferred is { } want)
        {
            for (int i = 0; i < adapters.Count; i++)
            {
                if (adapters[i].Identity == want)
                    return adapters[i];
            }

            fellBack = true;
        }

        return adapters.Count > 0 ? adapters[0] : null;
    }

    /// <summary>[Query] Picker label: name, dedicated VRAM in GiB, and a marker on the adapter driving a display.</summary>
    public static string Label(RenderAdapterInfo adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        double gib = adapter.DedicatedVideoMemoryBytes / (1024d * 1024d * 1024d);
        string vram = adapter.DedicatedVideoMemoryBytes == 0
            ? "shared memory"
            : $"{gib:0.#} GiB";
        string display = adapter.HasAttachedOutput ? " · монитор" : string.Empty;
        string ordinal = adapter.Identity.Ordinal > 0 ? $" #{adapter.Identity.Ordinal + 1}" : string.Empty;
        return $"{adapter.Name}{ordinal} ({vram}){display}";
    }
}
