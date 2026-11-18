using System.Diagnostics;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// Engine-side effect host: asset paths resolve next to the executable, diagnostics go to the trace log and
/// SkSL is the only shader language this backend compiles. Shared by every effect the viewport instantiates.
/// </summary>
internal sealed class EffectHost : IEffectHost
{
    public string ResolveAssetPath(string relativePath) => Path.Combine(AppContext.BaseDirectory, relativePath);

    public void Log(string message) => Trace.WriteLine($"[effects] {message}");

    public bool SupportsShaderLanguage(ShaderLanguage language) => language == ShaderLanguage.SkSl;
}
