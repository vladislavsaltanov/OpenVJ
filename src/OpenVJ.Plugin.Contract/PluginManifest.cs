namespace OpenVJ.Plugin.Contract;

/// <summary>Plugin identity from plugin.json; AbiVersion 1 is frozen in Phase 3 (spec §14).</summary>
public sealed record PluginManifest(
    string Id,
    string Name,
    string Version,
    int AbiVersion,
    string Author);
