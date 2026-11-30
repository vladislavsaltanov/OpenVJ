using OpenVJ.Platform.Win.Rendering;
using OpenVJ.Plugin.Contract;
using SkiaSharp;
using Xunit;

namespace OpenVJ.Tests.Rendering;

/// <summary>
/// Pins the first-Build invariant without a GPU: SkiaSharp's uniform buffer is uninitialized, and a field
/// whose value equals the zeroed blob is never re-written by WriteField, so construction must dirty every
/// field or a zero-valued uniform reads heap garbage on the first frame.
/// </summary>
public sealed class CompiledSkShaderTests
{
    private const string ZeroUniformSkSl = """
        uniform float amount;
        half4 main(float2 p) { return half4(amount, amount, amount, 1.0); }
        """;

    [Fact]
    public void FirstBuild_PushesEveryFieldIncludingZeroValuedOnes()
    {
        using SKRuntimeEffect? effect = SKRuntimeEffect.CreateShader(ZeroUniformSkSl, out string errors);
        Assert.True(effect is not null && string.IsNullOrEmpty(errors), $"SkSL compile failed: {errors}");

        using CompiledSkShader shader = new(
            effect!, [new UniformField("amount", ParamType.Float, 0, sizeof(float))]);

        Assert.True(shader.IsFieldDirty("amount"));

        using SKShader? built = shader.Build(new byte[sizeof(float)]);
        Assert.NotNull(built);
        Assert.False(shader.IsFieldDirty("amount"));
    }
}
