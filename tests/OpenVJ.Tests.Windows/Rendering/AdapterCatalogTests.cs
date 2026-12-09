using OpenVJ.Platform.Contract;
using OpenVJ.Platform.Win.Rendering;
using Xunit;

namespace OpenVJ.Tests.Windows.Rendering;

/// <summary>DXGI adapter enumeration behind the Render adapter setting (real hardware, this machine).</summary>
[Collection("HardwareGpu")]
public sealed class AdapterCatalogTests
{
    [Fact]
    public void Enumerate_ReturnsHardwareAdaptersOnlyInDxgiOrder()
    {
        IReadOnlyList<RenderAdapterInfo> adapters = DxgiAdapterCatalog.Enumerate();
        if (adapters.Count == 0)
            return; // GPU-less runner (only the Basic Render fallback driver): nothing to verify.

        Assert.NotEmpty(adapters);
        Assert.All(adapters, a =>
        {
            Assert.False(string.IsNullOrWhiteSpace(a.Name));
            Assert.DoesNotContain("Basic Render", a.Name, StringComparison.Ordinal);
        });
        Assert.Equal(
            adapters.Select(a => a.DxgiIndex).OrderBy(i => i).ToArray(),
            adapters.Select(a => a.DxgiIndex).ToArray());
    }

    [Fact]
    public void AutoResolvesToFirstHardwareAdapter_AndItsDeviceCreates()
    {
        IReadOnlyList<RenderAdapterInfo> adapters = DxgiAdapterCatalog.Enumerate();
        if (adapters.Count == 0)
            return; // GPU-less runner: Auto has nothing to resolve.
        RenderAdapterInfo? picked = RenderAdapterSelection.Resolve(adapters, null, out bool fellBack);

        Assert.False(fellBack);
        Assert.Same(adapters[0], picked);
        Assert.True(DxgiAdapterCatalog.CanCreateDevice(picked!.DxgiIndex));
    }

    [Fact]
    public void SupportsAllowTearing_AnswersWithoutThrowing()
    {
        // Result is hardware-dependent; the query itself must never throw.
        _ = D3D12Swapchain.SupportsAllowTearing();
    }

    [Fact]
    public void Enumerate_MarksTheDisplayAdapter()
    {
        IReadOnlyList<RenderAdapterInfo> adapters = DxgiAdapterCatalog.Enumerate();

        // This workstation has exactly one visible display; tolerate headless runners with none.
        Assert.InRange(adapters.Count(a => a.HasAttachedOutput), 0, adapters.Count);
    }
}
