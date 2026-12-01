using System.Reflection;
using OpenVJ.Platform.Contract;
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

    [Fact]
    public void Control_ReferencesNeitherSkiaSharpNorAvalonia()
        => AssertQuarantined(Assembly.Load(new AssemblyName("OpenVJ.Control")));

    [Fact]
    public void Audio_ReferencesNeitherSkiaSharpNorAvalonia()
        => AssertQuarantined(Assembly.Load(new AssemblyName("OpenVJ.Audio")));

    [Fact]
    public void PlatformContract_ReferencesNeitherSkiaSharpNorAvalonia()
        => AssertQuarantined(typeof(IRenderHost).Assembly);

    /// <summary>
    /// Platform seams (plan Task 7): this assembly must restore and run without the Windows stack — that is what the
    /// Ubuntu CI job proves. A reference here would make every core test Windows-only again. The Inference guard
    /// moved to OpenVJ.Tests.Windows with the assembly it checks.
    /// </summary>
    [Fact]
    public void CoreTests_DoNotReferenceWindowsPlatforms()
    {
        string[] forbidden = typeof(ArchitectureTests).Assembly.GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty)
            .Where(name => name.StartsWith("OpenVJ.Platform.Win", StringComparison.Ordinal)
                || name.StartsWith("OpenVJ.Inference", StringComparison.Ordinal)
                || name.StartsWith("OpenVJ.VCam.Win", StringComparison.Ordinal)
                || name.StartsWith("Vortice", StringComparison.Ordinal)
                || name.StartsWith("Windows.Win32", StringComparison.Ordinal))
            .ToArray();

        Assert.Empty(forbidden);
    }

    /// <summary>
    /// The platform contract must stay implementable off Windows: no Vortice or Windows SDK reference may leak in,
    /// otherwise macOS cannot satisfy the same interfaces without the Windows packages.
    /// </summary>
    [Fact]
    public void PlatformContract_ReferencesNoPlatformPackages()
    {
        string[] forbidden = typeof(IRenderHost).Assembly.GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty)
            .Where(name => name.StartsWith("Vortice", StringComparison.Ordinal)
                || name.StartsWith("Microsoft.Windows.CsWin32", StringComparison.Ordinal)
                || name.StartsWith("Windows.Win32", StringComparison.Ordinal))
            .ToArray();

        Assert.Empty(forbidden);
    }

    /// <summary>
    /// Platform seams (plan Tasks 2 and 4): the desktop shell reaches the renderer and the recorder only through
    /// <see cref="IEngineRenderBackend"/> and <see cref="IVideoEncoder"/>; the D3D12/Skia and Media Foundation
    /// implementations live in OpenVJ.Platform.Win, so the shell must not link Skia or any Vortice package.
    /// </summary>
    [Fact]
    public void Desktop_ReferencesNoRendererPackages()
    {
        string[] forbidden = Assembly.Load(new AssemblyName("OpenVJ.Desktop")).GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty)
            .Where(name => name.StartsWith("SkiaSharp", StringComparison.Ordinal)
                || name.StartsWith("Vortice", StringComparison.Ordinal))
            .ToArray();

        Assert.Empty(forbidden);
    }

    /// <summary>
    /// Platform seams (plan Task 6): the shared shell is a net10.0 library that receives an
    /// <see cref="IPlatformRigFactory"/>; it must not link the Windows platform, the inference runtime, or any
    /// renderer package, so the same assembly can run under a macOS host.
    /// </summary>
    [Fact]
    public void Desktop_ReferencesNoPlatformWinOrInference()
    {
        string[] forbidden = Assembly.Load(new AssemblyName("OpenVJ.Desktop")).GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty)
            .Where(name => name.StartsWith("OpenVJ.Platform.Win", StringComparison.Ordinal)
                || name.StartsWith("OpenVJ.Inference", StringComparison.Ordinal)
                || name.StartsWith("Vortice", StringComparison.Ordinal)
                || name.StartsWith("SkiaSharp", StringComparison.Ordinal))
            .ToArray();

        Assert.Empty(forbidden);
    }

    /// <summary>
    /// Platform-neutral desktop shell must not declare Win32/native P/Invokes directly; OS windowing and native calls
    /// belong in platform adapters behind <see cref="IPlatformRig"/>.
    /// </summary>
    [Fact]
    public void Desktop_HasNoNativePInvokes()
    {
        Assembly desktop = Assembly.Load(new AssemblyName("OpenVJ.Desktop"));
        const BindingFlags allMembers =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        List<string> offenders = [];

        foreach (Type type in desktop.GetTypes())
        {
            foreach (MethodInfo method in type.GetMethods(allMembers))
            {
                bool hasPInvokeFlag = (method.Attributes & MethodAttributes.PinvokeImpl) != 0;
                bool hasPInvokeAttr = method.GetCustomAttributesData().Any(attr =>
                    attr.AttributeType.FullName is "System.Runtime.InteropServices.DllImportAttribute"
                    or "System.Runtime.InteropServices.LibraryImportAttribute");
                if (hasPInvokeFlag || hasPInvokeAttr)
                    offenders.Add($"{type.FullName}.{method.Name}");
            }
        }

        Assert.Empty(offenders);
    }

    /// <summary>
    /// Spec §5.3: plugin-facing refs are opaque. A raw pointer in the contract would let a plugin bypass the
    /// backend's slot table (and crash a Metal/D3D port), so no public member may carry one.
    /// </summary>
    [Fact]
    public void PluginContract_ExposesNoNativePointers()
    {
        List<string> offenders = [];

        foreach (Type type in typeof(GpuTextureRef).Assembly.GetExportedTypes())
        {
            foreach (MemberInfo member in type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            {
                Type? memberType = member switch
                {
                    PropertyInfo property => property.PropertyType,
                    FieldInfo field => field.FieldType,
                    MethodInfo method => method.ReturnType,
                    _ => null,
                };
                if (memberType is not null && IsPointer(memberType))
                    offenders.Add($"{type.Name}.{member.Name}");

                if (member is not MethodInfo call)
                    continue;

                foreach (ParameterInfo parameter in call.GetParameters())
                {
                    if (IsPointer(parameter.ParameterType))
                        offenders.Add($"{type.Name}.{call.Name}({parameter.ParameterType.Name})");
                }
            }
        }

        Assert.Empty(offenders);
    }

    private static bool IsPointer(Type type) => type == typeof(IntPtr) || type == typeof(UIntPtr);

    private static void AssertQuarantined(Assembly assembly)
    {
        string[] forbidden = assembly.GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty)
            .Where(name => ForbiddenPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)))
            .ToArray();

        Assert.Empty(forbidden);
    }
}
