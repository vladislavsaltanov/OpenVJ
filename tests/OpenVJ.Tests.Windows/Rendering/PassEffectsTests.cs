using System;
using System.Buffers.Binary;
using System.Linq;
using OpenVJ.Platform.Win.Rendering;
using OpenVJ.Effects;
using OpenVJ.Tests.Effects;
using OpenVJ.Plugin.Contract;
using SkiaSharp;
using Xunit;

namespace OpenVJ.Tests.Rendering;

/// <summary>
/// Headless SkSL checks for the ten DoD stress passes (step-4 §4). SKRuntimeEffect compiles on the CPU, so
/// these run where D3D12 is unavailable: they prove every source builds, declares the srcTex child the
/// backend binds and carries both the phase and engine-written resolution uniforms, without creating a device.
/// </summary>
public sealed class PassEffectsTests
{
    /// <summary>Every pass source with its id, so a failure names the pass instead of a line number.</summary>
    public static TheoryData<string, string> PassSources()
    {
        TheoryData<string, string> data = new();
        foreach (PassEffect pass in PassEffects.CreatePasses(StubCompile, StubDraw))
            data.Add(pass.Id, pass.SkSl);

        return data;
    }

    [Theory]
    [MemberData(nameof(PassSources))]
    public void PassSkSl_CompilesAndDeclaresSourceChild(string id, string sksl)
    {
        using SKRuntimeEffect effect = SKRuntimeEffect.CreateShader(sksl, out string errors);

        // A clean compile reports null errors on this SkiaSharp line; an empty string is equally clean.
        Assert.True(string.IsNullOrEmpty(errors), $"{id}: {errors}");
        Assert.NotNull(effect);

        IReadOnlyList<string> children = effect.Children ?? [];
        Assert.Contains(PassEffect.SourceChild, children);

        IReadOnlyList<string> uniforms = effect.Uniforms ?? [];
        Assert.Equal(["uPhase", "uResolution"], uniforms.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Factory_ReturnsTenEffectsWithUniqueIds()
    {
        PassEffect[] passes = PassEffects.CreatePasses(StubCompile, StubDraw);

        Assert.Equal(10, passes.Length);
        Assert.Equal(10, passes.Select(pass => pass.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.All(passes, pass => Assert.Equal(EffectCategory.Stylize, pass.Category));
        Assert.All(passes, pass =>
        {
            Assert.Equal(["phase", "uResolution"], pass.Params.Select(parameter => parameter.Id));
            EffectParam phase = pass.Params[0];
            Assert.Equal(ParamType.Float, phase.Type);
            Assert.Equal(0f, phase.Min);
            Assert.Equal(1f, phase.Max);

            EffectParam resolution = pass.Params[1];
            Assert.Equal(ParamType.Vec2, resolution.Type);
            Assert.True(resolution.AutoDriven);
        });
    }

    [Fact]
    public void Create_CompilesOnceBeforeTheFramePath()
    {
        int compileCalls = 0;
        PassEffect pass = PassEffects.CreatePasses((_, _, _) =>
        {
            compileCalls++;
            return new StubShader();
        }, StubDraw)[0];

        using PassEffect.Instance instance = (PassEffect.Instance)pass.Create(new CompilingEffectHost());
        Assert.Equal(1, compileCalls);

        instance.Process(default, new RecordingRenderContext(),
            new GpuTextureRef(1, 1280, 720, TexturePixelFormat.Rgba8),
            new GpuTextureRef(2, 1280, 720, TexturePixelFormat.Rgba8));
        Assert.Equal(1, compileCalls);
    }

    [Fact]
    public void Initialize_PacksTheCurrentFrameSizeAfterPhase()
    {
        byte[]? captured = null;
        PassEffect pass = PassEffects.CreatePasses(StubCompile,
            (_, _, _, block, _) => captured = block.ToArray())[0];
        using PassEffect.Instance instance = (PassEffect.Instance)pass.Create(new CompilingEffectHost());
        instance.Initialize(new FrameInfo(1920, 1080, 60, ColorMatrix.Bt709, ColorRange.Full));
        instance.Phase = 0.25f;

        instance.Process(default, new RecordingRenderContext(),
            new GpuTextureRef(1, 1920, 1080, TexturePixelFormat.Rgba8),
            new GpuTextureRef(2, 1920, 1080, TexturePixelFormat.Rgba8));

        Assert.NotNull(captured);
        Assert.Equal(12, captured.Length);
        Assert.Equal(0.25f, BinaryPrimitives.ReadSingleLittleEndian(captured.AsSpan(0)));
        Assert.Equal(1920f, BinaryPrimitives.ReadSingleLittleEndian(captured.AsSpan(4)));
        Assert.Equal(1080f, BinaryPrimitives.ReadSingleLittleEndian(captured.AsSpan(8)));
    }

    [Fact]
    public void BindChild_EnablesChildrenBuildAndUnbindDropsIt()
    {
        PassEffect pass = PassEffects.CreatePasses(StubCompile, StubDraw)[0];
        using SKRuntimeEffect effect = SKRuntimeEffect.CreateShader(pass.SkSl, out string errors);
        Assert.True(string.IsNullOrEmpty(errors));

        using CompiledSkShader shader = new(effect, PassEffect.Layout.ToArray());
        byte[] block = new byte[PassEffect.Layout.ToArray().Max(field => field.ByteOffset + field.ByteSize)];

        // Skia refuses to make a shader while the declared srcTex child is unbound: no silent black pass.
        Assert.Null(shader.Build(block));

        using SKImage image = SKImage.FromPixelCopy(
            new SKImageInfo(1, 1, SKColorType.Rgba8888, SKAlphaType.Premul), new byte[4]);
        using SKShader child = image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, SKMatrix.Identity);

        shader.BindChild(PassEffect.SourceChild, child);
        Assert.True(shader.HasBoundChildren);
        using (SKShader built = shader.Build(block))
            Assert.NotNull(built);

        shader.UnbindChildren();
        Assert.False(shader.HasBoundChildren);

        // Unknown child names are rejected instead of being registered silently.
        Assert.Throws<ArgumentException>(() => shader.BindChild("srcMissing", child));
    }

    [Fact]
    public void BindChild_RebindingTheSameWrapperAllocatesNothing()
    {
        // The backend binds one cached sampler per slot on every pass that reads it, so the child re-bind has to
        // short-circuit: one native children write per pass is what the 2 KB/frame budget (spec §17.1) cannot pay.
        PassEffect pass = PassEffects.CreatePasses(StubCompile, StubDraw)[1];
        using SKRuntimeEffect effect = SKRuntimeEffect.CreateShader(pass.SkSl, out string errors);
        Assert.True(string.IsNullOrEmpty(errors));

        using CompiledSkShader shader = new(effect, PassEffect.Layout.ToArray());
        using SKImage image = SKImage.FromPixelCopy(
            new SKImageInfo(4, 4, SKColorType.Rgba8888, SKAlphaType.Premul), new byte[4 * 4 * 4]);
        using SKShader child = image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, SKMatrix.Identity);

        // Warm: the first bind validates the child name and may allocate the container's slots.
        shader.BindChild(PassEffect.SourceChild, child);

        const int binds = 16;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < binds; i++)
            shader.BindChild(PassEffect.SourceChild, child);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0L, allocated);
        using SKShader built = shader.Build(new byte[PassEffect.Layout.ToArray().Max(field => field.ByteOffset + field.ByteSize)]);
        Assert.NotNull(built);
    }

    private static ICompiledShader StubCompile(string source, ShaderLanguage language, UniformField[] layout)
        => new StubShader();

    // The factory test never draws: the delegate only has to have the pass seam's shape.
    private static void StubDraw(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination,
        ReadOnlySpan<byte> uniformBlock, float phase)
    {
    }

    private sealed class StubShader : ICompiledShader
    {
    }
}
