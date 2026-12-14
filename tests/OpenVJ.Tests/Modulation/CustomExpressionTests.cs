using System;
using OpenVJ.Core.Modulation;
using Xunit;

namespace OpenVJ.Tests.Modulation;

/// <summary>
/// Control-domain custom function expression language: parser, evaluator, and edge semantics shared by the
/// control graph and the inspector validation label.
/// </summary>
public sealed class CustomExpressionTests
{
    private static float Eval(string source, float input = 0f, float[]? args = null,
        string inputName = "in", string[]? argNames = null)
    {
        Assert.True(CustomExpression.TryParse(source, inputName, argNames ?? [], out CustomExpression? expr, out string? error),
            $"Parse failed: {error}");
        Assert.NotNull(expr);
        return expr!.Evaluate(input, args ?? []);
    }

    private static string ParseError(string source, string inputName = "in", string[]? argNames = null)
    {
        Assert.False(CustomExpression.TryParse(source, inputName, argNames ?? [], out _, out string? error));
        Assert.False(string.IsNullOrWhiteSpace(error));
        return error!;
    }

    [Theory]
    [InlineData("1 + 2 * 3", 7f)]
    [InlineData("(1 + 2) * 3", 9f)]
    [InlineData("10 - 4 - 3", 3f)]
    [InlineData("12 / 2 / 3", 2f)]
    [InlineData("7 % 4", 3f)]
    [InlineData("2 ^ 3", 8f)]
    [InlineData("2 ^ 3 ^ 2", 512f)] // right-associative
    [InlineData("-2 ^ 2", -4f)]
    [InlineData("2 ^ -1", 0.5f)]
    [InlineData("- -3", 3f)]
    [InlineData("+4", 4f)]
    [InlineData("!0", 1f)]
    [InlineData("!2", 0f)]
    public void Operators_FollowPrecedenceAndAssociativity(string source, float expected)
    {
        Assert.Equal(expected, Eval(source), 4);
    }

    [Theory]
    [InlineData("1 < 2", 1f)]
    [InlineData("2 < 2", 0f)]
    [InlineData("2 <= 2", 1f)]
    [InlineData("3 > 2", 1f)]
    [InlineData("3 >= 4", 0f)]
    [InlineData("1 == 1", 1f)]
    [InlineData("1 != 2", 1f)]
    [InlineData("1 && 2", 1f)]
    [InlineData("1 && 0", 0f)]
    [InlineData("0 || 0", 0f)]
    [InlineData("0 || 3", 1f)]
    [InlineData("1 + 1 == 2 && 2 * 2 == 4", 1f)]
    [InlineData("0 ? 10 : 20", 20f)]
    [InlineData("1 ? 0 ? 1 : 2 : 3", 2f)]
    public void ComparisonsLogicAndTernary_YieldUnityOrSelectedBranch(string source, float expected)
    {
        Assert.Equal(expected, Eval(source), 4);
    }

    [Fact]
    public void Variables_ResolveInputAndNamedArguments()
    {
        float result = Eval("x * amount + bias", input: 2f, args: [0.5f, 1f],
            inputName: "x", argNames: ["amount", "bias"]);

        Assert.Equal(2f, result, 4);
    }

    [Fact]
    public void DefaultInputName_IsIn()
    {
        Assert.Equal(3f, Eval("in * 2", input: 1.5f), 4);
    }

    [Fact]
    public void ConstantsPiAndE_AreAvailable()
    {
        Assert.Equal(MathF.PI, Eval("pi"), 4);
        Assert.Equal(MathF.E, Eval("e"), 4);
    }

    [Theory]
    [InlineData("sin(pi / 2)", 1f)]
    [InlineData("cos(0)", 1f)]
    [InlineData("tan(0)", 0f)]
    [InlineData("abs(-3)", 3f)]
    [InlineData("sign(-3)", -1f)]
    [InlineData("sign(0)", 0f)]
    [InlineData("sign(5)", 1f)]
    [InlineData("min(3, 5)", 3f)]
    [InlineData("max(3, 5)", 5f)]
    [InlineData("clamp(5, 0, 1)", 1f)]
    [InlineData("clamp(-2, 0, 1)", 0f)]
    [InlineData("lerp(0, 10, 0.25)", 2.5f)]
    [InlineData("smoothstep(0.5, 0, 1)", 0.5f)]
    [InlineData("smoothstep(2, 0, 1)", 1f)]
    [InlineData("smoothstep(-1, 0, 1)", 0f)]
    [InlineData("fract(-0.25)", 0.75f)]
    [InlineData("floor(1.9)", 1f)]
    [InlineData("ceil(1.1)", 2f)]
    [InlineData("round(1.5)", 2f)]
    [InlineData("trunc(-1.9)", -1f)]
    [InlineData("sqrt(9)", 3f)]
    [InlineData("pow(2, 3)", 8f)]
    [InlineData("exp(0)", 1f)]
    [InlineData("log(e)", 1f)]
    [InlineData("log2(8)", 3f)]
    [InlineData("log10(100)", 2f)]
    [InlineData("atan2(1, 1)", MathF.PI / 4f)]
    public void Builtins_ComputeExpectedValues(string source, float expected)
    {
        Assert.Equal(expected, Eval(source), 4);
    }

    [Fact]
    public void DivisionAndModuloByZero_ReturnZero()
    {
        Assert.Equal(0f, Eval("1 / 0"), 4);
        Assert.Equal(0f, Eval("1 % 0"), 4);
        Assert.Equal(0f, Eval("0 / 0"), 4);
    }

    [Fact]
    public void NonFiniteResults_BecomeZero()
    {
        Assert.Equal(0f, Eval("sqrt(-1)"), 4);
        Assert.Equal(0f, Eval("log(0)"), 4);
        Assert.Equal(0f, Eval("1 / sqrt(0)"), 4);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1 +")]
    [InlineData("(1 + 2")]
    [InlineData("1 + 2)")]
    [InlineData("unknownVar + 1")]
    [InlineData("sin(1, 2)")]
    [InlineData("min(1)")]
    [InlineData("clamp(1, 2)")]
    [InlineData("1..2")]
    public void MalformedExpressions_ReturnParseError(string source)
    {
        ParseError(source);
    }

    [Fact]
    public void ParseError_MentionsPositionOrToken()
    {
        string error = ParseError("in + bogus");

        Assert.Contains("bogus", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ArgNames_MapByDeclarationOrder()
    {
        Assert.Equal(15f, Eval("a * 10 + b", args: [1f, 5f], argNames: ["a", "b"]), 4);
    }
}
