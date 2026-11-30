namespace OpenVJ.Plugin.Contract;

// Phase-0 minimal definition; NOT ABI-final (spec §14: abiVersion: 1 freezes in Phase 3).
/// <summary>
/// Engine services handed to an effect when it is instantiated. Compilation happens here, at instance
/// creation (between frames), never on the frame path — spec §6.3: the graph rebuilds its pass list, it never
/// recompiles shaders per frame.
/// </summary>
public interface IEffectHost
{
    string ResolveAssetPath(string relativePath);         // plugin-relative asset => absolute path on disk
    void Log(string message);
    bool SupportsShaderLanguage(ShaderLanguage language); // GPU capability probe

    /// <summary>[Query] Compiles (or returns the backend-cached) shader for a source and uniform layout.</summary>
    ICompiledShader CompileShader(string source, ShaderLanguage language, ReadOnlySpan<UniformField> layout);

    /// <summary>Creates a persistent GPU texture owned by the effect instance until released.</summary>
    GpuTextureRef CreateTexture(int width, int height, TexturePixelFormat format);

    /// <summary>Releases a persistent effect texture. Unknown/already-released refs are silent no-ops.</summary>
    void ReleaseTexture(GpuTextureRef texture);
}
