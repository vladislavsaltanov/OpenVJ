namespace OpenVJ.Plugin.Contract;

// Phase-0 minimal definition; NOT ABI-final (spec §14: abiVersion: 1 freezes in Phase 3).
public interface IEffectHost
{
    string ResolveAssetPath(string relativePath);         // plugin-relative asset => absolute path on disk
    void Log(string message);
    bool SupportsShaderLanguage(ShaderLanguage language); // GPU capability probe
}
