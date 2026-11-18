using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests;

/// <summary>Phase-0 smoke checks on the plugin ABI surface.</summary>
public sealed class ContractSmokeTests
{
    [Fact]
    public void DefaultGpuTextureRef_IsInvalid()
    {
        GpuTextureRef texture = default;

        Assert.False(texture.IsValid);
    }

    [Fact]
    public void PluginManifest_HasValueEquality()
    {
        PluginManifest left = new("openvj.effects", "OpenVJ Effects", "1.0.0", 1, "OpenVJ");
        PluginManifest right = new("openvj.effects", "OpenVJ Effects", "1.0.0", 1, "OpenVJ");

        Assert.Equal(left, right);
        Assert.Equal(left.GetHashCode(), right.GetHashCode());
    }

    [Fact]
    public void EffectParam_DefaultsToUnitRange()
    {
        EffectParam param = new("probability", ParamType.Float, "Probability", 0.5f);

        Assert.Equal(0f, param.Min);
        Assert.Equal(1f, param.Max);
        Assert.Equal(0.01f, param.Step);
    }
}
