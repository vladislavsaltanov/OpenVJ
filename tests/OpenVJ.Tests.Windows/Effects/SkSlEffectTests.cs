using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using OpenVJ.Platform.Win.Rendering;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
using SkiaSharp;
using Xunit;

namespace OpenVJ.Tests.Effects;

/// <summary>
/// Headless checks for the generic <see cref="SkSlEffect"/>: layout derivation, uniform-block packing and the
/// host compile seam. SKRuntimeEffect compiles on the CPU, so these run where D3D12 is unavailable.
/// </summary>
public sealed class SkSlEffectTests
{
    private static readonly FrameInfo Frame720 = new(1280, 720, 60, ColorMatrix.Bt709, ColorRange.Full);
    private static readonly GpuTextureRef SourceTexture = new(2, 1280, 720, TexturePixelFormat.Rgba8);
    private static readonly GpuTextureRef DestinationTexture = new(3, 1280, 720, TexturePixelFormat.Rgba8);

    /// <summary>Declares a Vec2 before a Float: both std140 and tight layouts agree on these offsets.</summary>
    private const string Vec2SkSl = """
        uniform shader srcTex;
        uniform float2 bias;
        uniform float amount;

        half4 main(float2 p) {
            return srcTex.eval(p + bias * amount);
        }
        """;

    private const string AmountOnlySkSl = """
        uniform shader srcTex;
        uniform float amount;

        half4 main(float2 p) {
            return srcTex.eval(p + float2(amount * 4.0, 0.0));
        }
        """;

    private const string HistoryOneSkSl = """
        uniform shader srcTex;
        uniform shader histTex;

        half4 main(float2 p) {
            return (srcTex.eval(p) + histTex.eval(p)) * 0.5;
        }
        """;

    private const string HistoryEightSkSl = """
        uniform shader srcTex;
        uniform shader histTex;
        uniform shader histTex2;
        uniform shader histTex3;
        uniform shader histTex4;
        uniform shader histTex5;
        uniform shader histTex6;
        uniform shader histTex7;
        uniform shader histTex8;

        half4 main(float2 p) {
            half4 c = srcTex.eval(p) + histTex.eval(p) + histTex2.eval(p) + histTex3.eval(p)
                + histTex4.eval(p) + histTex5.eval(p) + histTex6.eval(p) + histTex7.eval(p) + histTex8.eval(p);
            return c * (1.0 / 9.0);
        }
        """;

    private const string HistoryMissingChildSkSl = """
        uniform shader srcTex;
        uniform shader histTex;
        uniform shader histTex2;
        uniform shader histTex3;
        uniform shader histTex4;
        uniform shader histTex5;
        uniform shader histTex6;
        uniform shader histTex7;

        half4 main(float2 p) {
            return srcTex.eval(p) + histTex7.eval(p);
        }
        """;

    private const string HistorySecondOnlySkSl = """
        uniform shader srcTex;
        uniform shader histTex2;
        half4 main(float2 p) { return srcTex.eval(p) + histTex2.eval(p); }
        """;

    private const string HistoryTwentiethSkSl = """
        uniform shader srcTex;
        uniform shader histTex;
        uniform shader histTex20;
        half4 main(float2 p) { return srcTex.eval(p) + histTex20.eval(p); }
        """;

    private const string HistoryCommentOnlySkSl = """
        uniform shader srcTex;
        uniform shader histTex;
        // uniform shader histTex2;
        half4 main(float2 p) { return srcTex.eval(p) + histTex.eval(p); }
        """;

    [Fact]
    public void DefaultVisibility_IsTrue()
    {
        SkSlEffect effect = CreateVec2Effect();

        Assert.True(effect.IsVisible);
    }

    [Fact]
    public void Layout_DerivesOffsetsInDeclarationOrder()
    {
        UniformField[] layout = CreateVec2Effect().Layout.ToArray();

        Assert.Equal(2, layout.Length);
        Assert.Equal(new UniformField("bias", ParamType.Vec2, 0, 8), layout[0]);
        Assert.Equal(new UniformField("amount", ParamType.Float, 8, 4), layout[1]);
    }

    [Fact]
    public void SkSl_CompilesAndUniformSizeMatchesTheLayout()
    {
        SkSlEffect effect = CreateVec2Effect();
        using SKRuntimeEffect shader = SKRuntimeEffect.CreateShader(effect.SkSl, out string errors);

        Assert.True(shader is not null && string.IsNullOrEmpty(errors), errors);
        IReadOnlyList<string> children = shader.Children ?? [];
        Assert.Contains("srcTex", children);
        Assert.Equal(12, (int)shader.UniformSize);
    }

    [Fact]
    public void Process_BeforeSetParams_PacksDeclaredDefaults()
    {
        using IEffectInstance instance = CreateVec2Effect().Create(new CompilingEffectHost());
        instance.Initialize(Frame720);
        RecordingRenderContext render = new();

        instance.Process(default, render, SourceTexture, DestinationTexture);

        byte[] block = Assert.Single(render.Passes).Block;
        Assert.Equal(12, block.Length);
        Assert.Equal(0.25f, Read(block, 0));
        Assert.Equal(-0.5f, Read(block, 4));
        Assert.Equal(0.75f, Read(block, 8));
    }

    [Fact]
    public void WithHistory_RequiresEveryChildUpToTheDeclaredDepth()
    {
        SkSlEffect effect = new SkSlEffect("test.history.missing", "History Missing", EffectCategory.Feedback,
            HistoryMissingChildSkSl);

        Assert.Throws<ArgumentException>(() => effect.WithHistory(8));
    }

    [Fact]
    public void WithHistory_DoesNotAcceptHistTex2AsHistTex()
    {
        SkSlEffect effect = new SkSlEffect("test.history.second-only", "History Second Only", EffectCategory.Feedback,
            HistorySecondOnlySkSl);

        Assert.Throws<ArgumentException>(() => effect.WithHistory(1));
    }

    [Fact]
    public void WithHistory_DoesNotAcceptHistTex20AsHistTex2()
    {
        SkSlEffect effect = new SkSlEffect("test.history.twentieth", "History Twentieth", EffectCategory.Feedback,
            HistoryTwentiethSkSl);

        Assert.Throws<ArgumentException>(() => effect.WithHistory(2));
    }

    [Fact]
    public void WithHistory_IgnoresChildNamesThatAppearOnlyInComments()
    {
        SkSlEffect effect = new SkSlEffect("test.history.comment", "History Comment", EffectCategory.Feedback,
            HistoryCommentOnlySkSl);

        Assert.Throws<ArgumentException>(() => effect.WithHistory(2));
    }

    [Fact]
    public void Process_EightFrameHistory_RequestsFramesOneThroughEightAndUsesDrawPassHistory()
    {
        SkSlEffect effect = new SkSlEffect("test.history.eight", "History Eight", EffectCategory.Feedback,
            HistoryEightSkSl).WithHistory(8);
        using IEffectInstance instance = effect.Create(new CompilingEffectHost());
        instance.Initialize(Frame720);
        RecordingRenderContext render = new();

        instance.Process(default, render, SourceTexture, DestinationTexture);

        Assert.Equal(Enumerable.Range(1, 8), render.RequestedHistoryFrames);
        HistoryDrawCall pass = Assert.Single(render.HistoryPasses);
        Assert.Equal(SourceTexture, pass.Source);
        Assert.Equal(DestinationTexture, pass.Destination);
        Assert.Equal(Enumerable.Range(1, 8).Select(frame => new GpuTextureRef(100 + frame, 1280, 720,
            TexturePixelFormat.Rgba8)), pass.History);
        Assert.Equal(0, render.TempRentals);
    }

    [Fact]
    public void Process_OneFrameHistory_KeepsDrawPass2()
    {
        SkSlEffect effect = new SkSlEffect("test.history.one", "History One", EffectCategory.Feedback,
            HistoryOneSkSl).WithHistory(1);
        using IEffectInstance instance = effect.Create(new CompilingEffectHost());
        instance.Initialize(Frame720);
        RecordingRenderContext render = new();

        instance.Process(default, render, SourceTexture, DestinationTexture);

        Assert.Equal([1], render.RequestedHistoryFrames);
        Assert.Single(render.Passes);
        Assert.Empty(render.HistoryPasses);
        Assert.Equal(0, render.TempRentals);
    }

    [Fact]
    public void Process_EightFrameHistory_SteadyStateDoesNotAllocate()
    {
        SkSlEffect effect = new SkSlEffect("test.history.alloc", "History Alloc", EffectCategory.Feedback,
            HistoryEightSkSl).WithHistory(8);
        using IEffectInstance instance = effect.Create(new CompilingEffectHost());
        instance.Initialize(Frame720);
        CountingRenderContext render = new();
        instance.Process(default, render, SourceTexture, DestinationTexture); // warm-up
        int drawsBefore = render.HistoryDrawCount;
        int requestsBefore = render.HistoryRequestCount;

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
            instance.Process(default, render, SourceTexture, DestinationTexture);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(drawsBefore + 100, render.HistoryDrawCount);
        Assert.Equal(requestsBefore + 800, render.HistoryRequestCount);
        Assert.True(allocated < 512, $"100 steady multi-history frames allocated {allocated} bytes.");
    }

    [Fact]
    public void HistorySelector_MapsIndexSevenToTheEighthCommittedFrame()
    {
        const string sksl = """
            uniform shader srcTex;
            uniform shader histTex;
            uniform shader histTex2;
            uniform shader histTex3;
            uniform shader histTex4;
            uniform shader histTex5;
            uniform shader histTex6;
            uniform shader histTex7;
            uniform shader histTex8;
            half4 historyFrame(float2 p, float index) {
                if (index < 0.5) return histTex.eval(p);
                if (index < 1.5) return histTex2.eval(p);
                if (index < 2.5) return histTex3.eval(p);
                if (index < 3.5) return histTex4.eval(p);
                if (index < 4.5) return histTex5.eval(p);
                if (index < 5.5) return histTex6.eval(p);
                if (index < 6.5) return histTex7.eval(p);
                return histTex8.eval(p);
            }
            half4 main(float2 p) { return historyFrame(p, 7.0); }
            """;
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(4, 4);
        harness.SetHistoryFrame(1, 255, 0, 0, 255);
        harness.SetHistoryFrame(2, 0, 255, 0, 255);
        harness.SetHistoryFrame(3, 0, 0, 255, 255);
        harness.SetHistoryFrame(4, 255, 255, 0, 255);
        harness.SetHistoryFrame(5, 0, 255, 255, 255);
        harness.SetHistoryFrame(6, 255, 0, 255, 255);
        harness.SetHistoryFrame(7, 64, 64, 64, 255);
        harness.SetHistoryFrame(8, 32, 64, 128, 255);
        SkSlEffect effect = new SkSlEffect("test.history.child8", "History Child 8", EffectCategory.Feedback,
            sksl).WithHistory(8);
        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(4, 4, 60, ColorMatrix.Bt709, ColorRange.Full));
        GpuTextureRef source = harness.CreateSolidSlot(255, 255, 255, 255);
        GpuTextureRef destination = harness.CreateTexture(4, 4, TexturePixelFormat.Rgba8);

        instance.Process(default, harness, source, destination);

        Assert.Equal(new byte[] { 32, 64, 128, 255 }, harness.ReadRgba(destination).Take(4));
    }

    [Fact]
    public void HistoryChildEight_MissingFrameFallsBackToSource()
    {
        const string sksl = """
            uniform shader srcTex;
            uniform shader histTex;
            uniform shader histTex2;
            uniform shader histTex3;
            uniform shader histTex4;
            uniform shader histTex5;
            uniform shader histTex6;
            uniform shader histTex7;
            uniform shader histTex8;
            half4 main(float2 p) { return histTex8.eval(p); }
            """;
        using EffectGoldenTests.CpuSkiaRenderHarness harness = new(4, 4);
        harness.ClearHistory();
        SkSlEffect effect = new SkSlEffect("test.history.fallback", "History Fallback", EffectCategory.Feedback,
            sksl).WithHistory(8);
        using IEffectInstance instance = effect.Create(harness);
        instance.Initialize(new FrameInfo(4, 4, 60, ColorMatrix.Bt709, ColorRange.Full));
        GpuTextureRef source = harness.CreateSolidSlot(0, 255, 0, 255);
        GpuTextureRef destination = harness.CreateTexture(4, 4, TexturePixelFormat.Rgba8);

        instance.Process(default, harness, source, destination);

        Assert.Equal(new byte[] { 0, 255, 0, 255 }, harness.ReadRgba(destination).Take(4));
    }

    [Fact]
    public void SetParams_PacksAVec2AtItsDeclaredOffsets()
    {
        using IEffectInstance instance = CreateVec2Effect().Create(new CompilingEffectHost());
        instance.Initialize(Frame720);
        RecordingRenderContext render = new();

        instance.SetParams([new ParamValue(1.5f, -2.5f), ParamValue.Of(0.25f)]);
        instance.Process(default, render, SourceTexture, DestinationTexture);

        byte[] block = Assert.Single(render.Passes).Block;
        Assert.Equal(12, block.Length);
        Assert.Equal(1.5f, Read(block, 0));
        Assert.Equal(-2.5f, Read(block, 4));
        Assert.Equal(0.25f, Read(block, 8));
    }

    [Fact]
    public void Layout_TextureParamContributesNoUniformAndNoBytes()
    {
        SkSlEffect effect = new("test.texture", "Test Texture", EffectCategory.Stylize, AmountOnlySkSl,
            new EffectParam("mask", ParamType.Texture, "Mask", 0f),
            new EffectParam("amount", ParamType.Float, "Amount", 0.5f));

        UniformField field = Assert.Single(effect.Layout.ToArray());
        Assert.Equal(new UniformField("amount", ParamType.Float, 0, 4), field);

        using IEffectInstance instance = effect.Create(new CompilingEffectHost());
        RecordingRenderContext render = new();
        instance.Process(default, render, SourceTexture, DestinationTexture);
        Assert.Equal(4, Assert.Single(render.Passes).Block.Length);
    }

    [Fact]
    public void Process_UnchangedParams_DoesNotAllocate()
    {
        using IEffectInstance instance = CreateVec2Effect().Create(new CompilingEffectHost());
        instance.Initialize(Frame720);
        ParamValue[] values = [new ParamValue(1f, 2f), ParamValue.Of(0.5f)];
        instance.SetParams(values);
        CountingRenderContext render = new();
        instance.Process(default, render, SourceTexture, DestinationTexture); // warm-up: first-frame lazies
        int passesBefore = render.DrawPassCount;

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            instance.SetParams(values);
            instance.Process(default, render, SourceTexture, DestinationTexture);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(passesBefore + 100, render.DrawPassCount);
        Assert.True(allocated < 512, $"100 steady frames allocated {allocated} bytes.");
    }

    [Fact]
    public void Create_UnsupportedShaderLanguage_Throws()
    {
        CompilingEffectHost host = new() { SupportsShaders = false };

        Assert.Throws<NotSupportedException>(() => CreateVec2Effect().Create(host));
    }

    [Fact]
    public void Layout_AlignsVec3AndColorPerStd140()
    {
        const string sksl = """
            uniform shader srcTex;
            uniform float a;
            uniform float3 b;
            uniform float c;
            uniform float4 d;
            half4 main(float2 p) { float4 v = float4(b.x * c, b.y, b.z, d.x) + d; return half4(v.rgb * a, v.a); }
            """;

        SkSlEffect effect = new("t.layout", "Layout", EffectCategory.Stylize, sksl,
            new EffectParam("a", ParamType.Float, "A", 0f),
            new EffectParam("b", ParamType.Vec3, "B", new ParamValue(0f, 0f, 0f)),
            new EffectParam("c", ParamType.Float, "C", 0f),
            new EffectParam("d", ParamType.Color, "D", new ParamValue(0f, 0f, 0f, 1f)));

        UniformField[] layout = effect.Layout.ToArray();

        Assert.Equal(0, layout[0].ByteOffset);   // float a
        Assert.Equal(4, layout[1].ByteOffset);   // float3 packs right after a: Skia does not pad to 16
        Assert.Equal(16, layout[2].ByteOffset);  // float c follows the 12-byte float3
        Assert.Equal(20, layout[3].ByteOffset);  // float4 follows c
        Assert.Equal(16, layout[3].ByteSize);

        using SKRuntimeEffect compiled = SKRuntimeEffect.CreateShader(sksl, out string errors);
        Assert.True(compiled is not null && string.IsNullOrEmpty(errors), errors);
        Assert.Equal((int)compiled.UniformSize, layout[3].ByteOffset + layout[3].ByteSize);
    }

    [Fact]
    public void Ctor_DuplicateParameterIds_Throws()
    {
        Assert.Throws<ArgumentException>(() => new SkSlEffect("test.duplicate", "Duplicate", EffectCategory.Stylize,
            Vec2SkSl,
            new EffectParam("bias", ParamType.Vec2, "Bias", new ParamValue(0f, 0f)),
            new EffectParam("bias", ParamType.Float, "Bias Again", 0f)));
    }

    [Fact]
    public void Ctor_SourceWithoutTheSourceChild_Throws()
    {
        const string source = "uniform float amount; half4 main(float2 p) { return half4(amount); }";

        Assert.Throws<ArgumentException>(() =>
            new SkSlEffect("test.nochild", "No Child", EffectCategory.Stylize, source,
                new EffectParam("amount", ParamType.Float, "Amount", 0f)));
    }

    [Fact]
    public void WithInputs_ValidatesShaderChildrenAndPassesHasInputsAndFallbacks()
    {
        const string multiSksl = """
            uniform shader srcTex0;
            uniform shader srcTex1;
            uniform half4 uHasInputs;
            half4 main(float2 p) {
                half4 a = srcTex0.eval(p);
                half4 b = srcTex1.eval(p);
                return mix(a, a + b, uHasInputs.y);
            }
            """;

        SkSlEffect bad = new("test.multi.bad", "Bad", EffectCategory.Math,
            "uniform shader srcTex0; half4 main(float2 p) { return srcTex0.eval(p); }");
        Assert.Throws<ArgumentException>(() => bad.WithInputs(
            new EffectInputPort("a", "A"),
            new EffectInputPort("b", "B", PortFallbackKind.Black)));

        SkSlEffect good = new SkSlEffect("test.multi.good", "Good", EffectCategory.Math, multiSksl,
            new EffectParam(SkSlEffect.HasInputsId, ParamType.Color, "Has Inputs", default(ParamValue), 0f, 1f, 1f, AutoDriven: true))
            .WithInputs(
                new EffectInputPort("a", "A", PortFallbackKind.Transparent),
                new EffectInputPort("b", "B", PortFallbackKind.Black));

        CompilingEffectHost host = new();
        using IEffectInstance instance = good.Create(host);
        RecordingRenderContext render = new();
        GpuTextureRef srcA = new(1, 64, 64, TexturePixelFormat.Rgba8);
        GpuTextureRef dst = new(2, 64, 64, TexturePixelFormat.Rgba8);
        FrameContext ctx = new(0, 0d);

        instance.ProcessMulti(in ctx, render, [srcA, default], dst);

        Assert.Single(render.MultiPasses);
        MultiDrawCall call = render.MultiPasses[0];
        Assert.Equal(2, call.Sources.Length);
        Assert.True(call.Sources[0].IsValid);
        Assert.False(call.Sources[1].IsValid);
        Assert.Equal([PortFallbackKind.Transparent, PortFallbackKind.Black], call.Fallbacks);
        Assert.Equal(1f, Read(call.Block, 0));
        Assert.Equal(0f, Read(call.Block, 4));
    }

    [Fact]
    public void GradientParam_CompilesUniformArraysAndSetGradientsUpdatesWithoutAllocation()
    {
        const string gradSksl = """
            uniform shader srcTex;
            uniform float4 uGradColors[8];
            uniform float uGradPos[8];
            uniform float uGradCount;
            uniform float uGradStep;
            half4 main(float2 p) {
                half4 c = srcTex.eval(p);
                float t = clamp(float(c.r), 0.0, 1.0);
                float4 col = uGradColors[0];
                for (int i = 1; i < 8; i++) {
                    if (float(i) < uGradCount) {
                        float w = clamp((t - uGradPos[i - 1]) / max(uGradPos[i] - uGradPos[i - 1], 0.0001), 0.0, 1.0);
                        col = mix(col, uGradColors[i], mix(w, step(uGradPos[i], t), uGradStep));
                    }
                }
                return half4(half3(col.rgb), c.a);
            }
            """;

        SkSlEffect effect = new("test.grad", "Gradient Test", EffectCategory.Stylize, gradSksl,
            new EffectParam("gradient", ParamType.Gradient, "Gradient", GradientPresets.Duotone));

        CompilingEffectHost host = new();
        using IEffectInstance instance = effect.Create(host);
        RecordingRenderContext render = new();
        FrameContext ctx = new(0, 0d);

        GradientValue custom = GradientValue.Create([
            new(0f, 0.2f, 0.4f, 0.6f, 1f),
            new(1f, 0.9f, 0.1f, 0.5f, 1f),
        ], stepInterpolation: true);
        instance.SetGradients(new Dictionary<string, GradientValue> { ["gradient"] = custom });
        instance.Process(in ctx, render, SourceTexture, DestinationTexture);

        UniformField colorsField = effect.Layout.ToArray().Single(f => f.Name == SkSlEffect.GradColorsId);
        UniformField countField = effect.Layout.ToArray().Single(f => f.Name == SkSlEffect.GradCountId);
        UniformField stepField = effect.Layout.ToArray().Single(f => f.Name == SkSlEffect.GradStepId);
        byte[] block = render.Passes[0].Block;
        Assert.Equal(0.2f, Read(block, colorsField.ByteOffset), 4);
        Assert.Equal(0.9f, Read(block, colorsField.ByteOffset + 16), 4);
        Assert.Equal(2f, Read(block, countField.ByteOffset));
        Assert.Equal(1f, Read(block, stepField.ByteOffset));
    }

    [Fact]
    public void PhaseAccumulator_AdvancesMonotonicallyWhenSpeedIsModulatedAndRepeatsOnSameTimestamp()
    {
        const string phaseSksl = """
            uniform shader srcTex;
            uniform float speed;
            uniform float uPhase;
            half4 main(float2 p) { return srcTex.eval(p) * half(0.0 + uPhase * 0.0 + speed * 0.0 + 1.0); }
            """;

        SkSlEffect effect = new("test.phase", "Phase Test", EffectCategory.Generator, phaseSksl,
            new EffectParam("speed", ParamType.Float, "Speed", 1f, 0f, 4f),
            new EffectParam(SkSlEffect.PhaseId, ParamType.Float, "Phase", 0f, 0f, 1e6f, 0.01f, AutoDriven: true));

        CompilingEffectHost host = new();
        using IEffectInstance instance = effect.Create(host);
        RecordingRenderContext render = new();
        UniformField phaseField = effect.Layout.ToArray().Single(f => f.Name == SkSlEffect.PhaseId);

        instance.SetParams([ParamValue.Of(2f)]);
        instance.Process(new FrameContext(0, 1.0), render, SourceTexture, DestinationTexture);
        instance.Process(new FrameContext(0, 1.0), render, SourceTexture, DestinationTexture); // same timestamp -> dt=0
        instance.Process(new FrameContext(1, 1.5), render, SourceTexture, DestinationTexture); // +0.5 * 2 = 1.0
        instance.SetParams([ParamValue.Of(0.5f)]);
        instance.Process(new FrameContext(2, 2.5), render, SourceTexture, DestinationTexture); // 1.0 + 1.0 * 0.5 = 1.5

        Assert.Equal(0f, Read(render.Passes[0].Block, phaseField.ByteOffset), 4);
        Assert.Equal(0f, Read(render.Passes[1].Block, phaseField.ByteOffset), 4);
        Assert.Equal(1f, Read(render.Passes[2].Block, phaseField.ByteOffset), 4);
        Assert.Equal(1.5f, Read(render.Passes[3].Block, phaseField.ByteOffset), 4);
    }

    private static SkSlEffect CreateVec2Effect() => new(
        "test.vec2", "Test Vec2", EffectCategory.Stylize, Vec2SkSl,
        new EffectParam("bias", ParamType.Vec2, "Bias", new ParamValue(0.25f, -0.5f)),
        new EffectParam("amount", ParamType.Float, "Amount", 0.75f));

    private static float Read(byte[] block, int offset) => BinaryPrimitives.ReadSingleLittleEndian(block.AsSpan(offset));
}

/// <summary>One recorded fullscreen pass, with a private copy of the uniform block.</summary>
internal readonly record struct DrawPassCall(
    ICompiledShader Shader, GpuTextureRef Source, GpuTextureRef Destination, byte[] Block);

internal readonly record struct HistoryDrawCall(
    ICompiledShader Shader, GpuTextureRef Source, GpuTextureRef[] History, GpuTextureRef Destination, byte[] Block);

internal readonly record struct MultiDrawCall(
    ICompiledShader Shader, GpuTextureRef[] Sources, PortFallbackKind[] Fallbacks, GpuTextureRef Destination, byte[] Block);

/// <summary>Host stub that really compiles through Skia and proves every pass declares the srcTex child.</summary>
internal sealed class CompilingEffectHost : IEffectHost
{
    private int _nextTextureSlot = 10_000;

    public List<string> CompiledSources { get; } = [];

    public bool SupportsShaders { get; init; } = true;

    public string ResolveAssetPath(string relativePath) => relativePath;

    public void Log(string message)
    {
    }

    public bool SupportsShaderLanguage(ShaderLanguage language)
        => SupportsShaders && language == ShaderLanguage.SkSl;

    public ICompiledShader CompileShader(string source, ShaderLanguage language, ReadOnlySpan<UniformField> layout)
    {
        CompiledSources.Add(source);
        SKRuntimeEffect effect = SKRuntimeEffect.CreateShader(source, out string errors);
        Assert.True(effect is not null && string.IsNullOrEmpty(errors), $"SkSL did not compile: {errors}\n{source}");

        IReadOnlyList<string> children = effect.Children ?? [];
        if (!string.Equals(source, GenPlasmaEffect.SkSl, StringComparison.Ordinal))
            Assert.True(children.Contains("srcTex") || children.Contains("srcTex0"),
                $"Shader must declare 'srcTex' or 'srcTex0':\n{source}");

        // The declared layout must be exactly the shader's uniform interface: the packed block is sliced by it.
        string[] expected = layout.ToArray().Select(field => field.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(expected, (effect.Uniforms ?? []).Order(StringComparer.Ordinal));

        CompiledSkShader compiled = new(effect, layout.ToArray());
        int size = layout.Length == 0 ? 0 : layout.ToArray().Max(field => field.ByteOffset + field.ByteSize);
        byte[] probe = new byte[size];
        probe.AsSpan().Fill(0x3f);
        // Exercises the real field writes; an unbound srcTex child makes Skia return null, never throw.
        using SKShader? built = compiled.Build(probe);

        return compiled;
    }

    public GpuTextureRef CreateTexture(int width, int height, TexturePixelFormat format)
        => new(_nextTextureSlot++, width, height, format);

    public void ReleaseTexture(GpuTextureRef texture)
    {
    }
}

/// <summary>Render context stub: records passes and rents a synthetic temp per call.</summary>
internal sealed class RecordingRenderContext : IRenderContext
{
    public List<DrawPassCall> Passes { get; } = [];

    public List<HistoryDrawCall> HistoryPasses { get; } = [];

    public List<MultiDrawCall> MultiPasses { get; } = [];

    public List<int> RequestedHistoryFrames { get; } = [];

    public int TempRentals { get; private set; }

    public int BlitCount { get; private set; }

    public int ClearCount { get; private set; }

    public bool ThrowOnInvalidBlit { get; init; }

    public (int Width, int Height) LastTempSize { get; private set; }

    public GpuTextureRef LastTemp { get; private set; }

    public bool RentValidTemps { get; init; } = true;

    public GpuTextureRef GetHistoryFrame(int framesAgo)
    {
        RequestedHistoryFrames.Add(framesAgo);
        return new GpuTextureRef(100 + framesAgo, 1280, 720, TexturePixelFormat.Rgba8);
    }

    public GpuTextureRef GetMaskTexture() => default;

    public GpuTextureRef RentTempTexture(int width, int height, TexturePixelFormat format = TexturePixelFormat.Rgba8)
    {
        TempRentals++;
        LastTempSize = (width, height);
        LastTemp = RentValidTemps ? new GpuTextureRef(9, width, height, format) : default;
        return LastTemp;
    }

    public void DrawShader(ICompiledShader shader, GpuTextureRef target, ReadOnlySpan<byte> uniformBlock)
    {
    }

    public void DrawPass(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination,
        ReadOnlySpan<byte> uniformBlock)
        => Passes.Add(new DrawPassCall(shader, source, destination, uniformBlock.ToArray()));

    public void DrawPass2(ICompiledShader shader, GpuTextureRef source, GpuTextureRef history,
        GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
        => DrawPass(shader, source, destination, uniformBlock);

    public void DrawPassHistory(ICompiledShader shader, GpuTextureRef source,
        ReadOnlySpan<GpuTextureRef> history, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
        => HistoryPasses.Add(new HistoryDrawCall(shader, source, history.ToArray(), destination,
            uniformBlock.ToArray()));

    public void DrawPassMulti(ICompiledShader shader, ReadOnlySpan<GpuTextureRef> sources,
        ReadOnlySpan<PortFallbackKind> fallbacks, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
        => MultiPasses.Add(new MultiDrawCall(shader, sources.ToArray(), fallbacks.ToArray(), destination,
            uniformBlock.ToArray()));

    public void Clear(GpuTextureRef target)
    {
        ClearCount++;
    }

    public void Blit(GpuTextureRef source, GpuTextureRef target, BlendMode blend = BlendMode.Normal)
    {
        if (ThrowOnInvalidBlit && !source.IsValid)
            throw new InvalidOperationException("invalid source");
        BlitCount++;
    }

    public void Merge(GpuTextureRef target, ReadOnlySpan<GpuTextureRef> inputs, BlendMode blend, float opacity,
        bool swapInputs)
    {
    }
}

/// <summary>Allocation-free pass counter for the steady-frame assertion.</summary>
internal sealed class CountingRenderContext : IRenderContext
{
    public int DrawPassCount { get; private set; }

    public int HistoryDrawCount { get; private set; }

    public int HistoryRequestCount { get; private set; }

    public GpuTextureRef GetHistoryFrame(int framesAgo)
    {
        HistoryRequestCount++;
        return default;
    }

    public GpuTextureRef GetMaskTexture() => default;

    public GpuTextureRef RentTempTexture(int width, int height, TexturePixelFormat format = TexturePixelFormat.Rgba8)
        => default;

    public void DrawShader(ICompiledShader shader, GpuTextureRef target, ReadOnlySpan<byte> uniformBlock)
    {
    }

    public void DrawPass(ICompiledShader shader, GpuTextureRef source, GpuTextureRef destination,
        ReadOnlySpan<byte> uniformBlock)
        => DrawPassCount++;

    public void DrawPass2(ICompiledShader shader, GpuTextureRef source, GpuTextureRef history,
        GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
        => DrawPassCount++;

    public void DrawPassHistory(ICompiledShader shader, GpuTextureRef source,
        ReadOnlySpan<GpuTextureRef> history, GpuTextureRef destination, ReadOnlySpan<byte> uniformBlock)
        => HistoryDrawCount++;

    public void Blit(GpuTextureRef source, GpuTextureRef target, BlendMode blend = BlendMode.Normal)
    {
    }

    public void Merge(GpuTextureRef target, ReadOnlySpan<GpuTextureRef> inputs, BlendMode blend, float opacity,
        bool swapInputs)
    {
    }

    public void Clear(GpuTextureRef target)
    {
    }
}
