using System.Reflection;
using Xunit;

namespace OpenVJ.Tests.Windows;

/// <summary>
/// ABI quarantine guards that need the Windows-only assemblies (platform-seams Task 7): the core test project no
/// longer references OpenVJ.Inference, so its guard lives here.
/// </summary>
public sealed class ArchitectureWindowsTests
{
    [Fact]
    public void Inference_ReferencesNeitherSkiaSharpNorAvalonia()
    {
        string[] forbidden = Assembly.Load(new AssemblyName("OpenVJ.Inference")).GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty)
            .Where(name => name.StartsWith("SkiaSharp", StringComparison.Ordinal)
                || name.StartsWith("Avalonia", StringComparison.Ordinal))
            .ToArray();

        Assert.Empty(forbidden);
    }
}
