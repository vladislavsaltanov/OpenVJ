using OpenVJ.Platform.Contract;
using Xunit;

namespace OpenVJ.Tests.Platform;

public sealed class RenderAdapterTests
{
    private static readonly RenderAdapterInfo AmdIgpu = new(
        new RenderAdapterIdentity(0x1002, 0x164E, 0x00000000, 0x00, "AMD Radeon(TM) Graphics", 0),
        "AMD Radeon(TM) Graphics", 2UL * 1024 * 1024 * 1024, HasAttachedOutput: true, DxgiIndex: 0);

    private static readonly RenderAdapterInfo Nvidia = new(
        new RenderAdapterIdentity(0x10DE, 0x2504, 0x00000000, 0x00, "NVIDIA GeForce RTX 3060 Ti", 0),
        "NVIDIA GeForce RTX 3060 Ti", 8UL * 1024 * 1024 * 1024, HasAttachedOutput: false, DxgiIndex: 1);

    private static RenderAdapterInfo[] Both => [AmdIgpu, Nvidia];

    [Fact]
    public void Resolve_AutoPicksFirstHardwareAdapter()
    {
        RenderAdapterInfo? picked = RenderAdapterSelection.Resolve(Both, null, out bool fellBack);

        Assert.Same(AmdIgpu, picked); // pre-setting behavior: first non-software adapter
        Assert.False(fellBack);
    }

    [Fact]
    public void Resolve_PreferencePicksTheMatchingAdapter()
    {
        RenderAdapterInfo? picked = RenderAdapterSelection.Resolve(Both, Nvidia.Identity, out bool fellBack);

        Assert.Same(Nvidia, picked);
        Assert.False(fellBack);
    }

    [Fact]
    public void Resolve_MissingPreferenceFallsBackToAutoAndReportsIt()
    {
        RenderAdapterIdentity gone = new(0x8086, 0x9A49, 0x00000000, 0x00, "Intel UHD", 0);

        RenderAdapterInfo? picked = RenderAdapterSelection.Resolve(Both, gone, out bool fellBack);

        Assert.Same(AmdIgpu, picked);
        Assert.True(fellBack);
    }

    [Fact]
    public void Resolve_IdenticalCardsAreDisambiguatedByOrdinal()
    {
        RenderAdapterInfo second = Nvidia with
        {
            Identity = Nvidia.Identity with { Ordinal = 1 },
            DxgiIndex = 2,
        };

        RenderAdapterInfo? picked = RenderAdapterSelection.Resolve(
            [Nvidia, second], second.Identity, out bool fellBack);

        Assert.Same(second, picked);
        Assert.False(fellBack);
        Assert.Contains("#2", RenderAdapterSelection.Label(second), StringComparison.Ordinal);
    }

    [Fact]
    public void Identity_RoundTripsThroughTextForm()
    {
        RenderAdapterIdentity identity = Nvidia.Identity with { Ordinal = 1 };

        Assert.True(RenderAdapterIdentity.TryParse(identity.ToString(), out RenderAdapterIdentity parsed));
        Assert.Equal(identity, parsed);

        Assert.False(RenderAdapterIdentity.TryParse("not-an-adapter", out _));
        Assert.False(RenderAdapterIdentity.TryParse(null, out _));
        Assert.False(RenderAdapterIdentity.TryParse("ZZZZ:2504:0:0#0:NVIDIA", out _));
    }

    [Fact]
    public void Label_ShowsNameVramAndDisplayMarker()
    {
        Assert.Contains("RTX 3060 Ti", RenderAdapterSelection.Label(Nvidia), StringComparison.Ordinal);
        Assert.Contains("8 GiB", RenderAdapterSelection.Label(Nvidia), StringComparison.Ordinal);
        Assert.DoesNotContain("монитор", RenderAdapterSelection.Label(Nvidia), StringComparison.Ordinal);
        Assert.Contains("монитор", RenderAdapterSelection.Label(AmdIgpu), StringComparison.Ordinal);
    }
}
