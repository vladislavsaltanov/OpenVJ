using System;
using OpenVJ.Platform.Win.Rendering;
using OpenVJ.Effects;
using SkiaSharp;
using Xunit;

namespace OpenVJ.Tests.Rendering;

/// <summary>
/// Headless SkSL checks for gen.plasma (step-2 §9). No device is created here: SKRuntimeEffect compiles
/// SkSL on the CPU, so these run on CI where D3D12 is unavailable.
/// </summary>
public sealed class GenPlasmaSkSLTests
{
    [Fact]
    public void PlasmaSkSl_CompilesWithoutErrors()
    {
        using SKRuntimeEffect effect = SKRuntimeEffect.CreateShader(GenPlasmaEffect.SkSl, out string errors);

        Assert.True(string.IsNullOrEmpty(errors));
        Assert.NotNull(effect);
    }

    [Fact]
    public void WriteField_IdenticalBytes_KeepsBlobAndDirtyFlagClean()
    {
        using SKRuntimeEffect effect = CreatePlasmaEffect();
        using CompiledSkShader shader = new(effect, GenPlasmaEffect.Layout.ToArray());
        byte[] time = BitConverter.GetBytes(0.5f);

        shader.WriteField("iTime", time);
        Assert.True(shader.IsFieldDirty("iTime"));

        byte[] block = new byte[16];
        time.CopyTo(block, 0);
        using (SKShader built = shader.Build(block))
            Assert.NotNull(built);

        Assert.False(shader.IsFieldDirty("iTime"));

        shader.WriteField("iTime", time);

        Assert.False(shader.IsFieldDirty("iTime"));
        Assert.Equal(0.5f, BitConverter.ToSingle(shader.Blob[..sizeof(float)]));
    }

    [Fact]
    public void WriteField_ChangedBytes_UpdatesBlobAndDirtyFlag()
    {
        using SKRuntimeEffect effect = CreatePlasmaEffect();
        using CompiledSkShader shader = new(effect, GenPlasmaEffect.Layout.ToArray());

        shader.WriteField("iTime", BitConverter.GetBytes(1.25f));

        Assert.True(shader.IsFieldDirty("iTime"));
        Assert.Equal(1.25f, BitConverter.ToSingle(shader.Blob[..sizeof(float)]));
    }

    [Fact]
    public void WriteField_UnknownField_Throws()
    {
        using SKRuntimeEffect effect = CreatePlasmaEffect();
        using CompiledSkShader shader = new(effect, GenPlasmaEffect.Layout.ToArray());

        Assert.Throws<ArgumentException>(() => shader.WriteField("iNonexistent", new byte[4]));
    }

    private static SKRuntimeEffect CreatePlasmaEffect()
    {
        SKRuntimeEffect effect = SKRuntimeEffect.CreateShader(GenPlasmaEffect.SkSl, out string errors);
        Assert.True(string.IsNullOrEmpty(errors));

        return effect;
    }
}
