using System.Reflection;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests;

/// <summary>ABI quarantine guard (spec §5.3, §17.1 step 1): core assemblies never link Skia or Avalonia.</summary>
public sealed class ArchitectureTests
{
    private static readonly string[] ForbiddenPrefixes = ["SkiaSharp", "Avalonia"];

    [Fact]
    public void PluginContract_ReferencesNeitherSkiaSharpNorAvalonia()
        => AssertQuarantined(typeof(GpuTextureRef).Assembly);

    [Fact]
    public void Core_ReferencesNeitherSkiaSharpNorAvalonia()
        => AssertQuarantined(Assembly.Load(new AssemblyName("OpenVJ.Core")));

    [Fact]
    public void Effects_ReferencesNeitherSkiaSharpNorAvalonia()
        => AssertQuarantined(Assembly.Load(new AssemblyName("OpenVJ.Effects")));

    private static void AssertQuarantined(Assembly assembly)
    {
        string[] forbidden = assembly.GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty)
            .Where(name => ForbiddenPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)))
            .ToArray();

        Assert.Empty(forbidden);
    }
}
