using System.Collections.Generic;
using System.Collections.Immutable;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Scene;

/// <summary>
/// Custom function node metadata: shared data record, identifier rules for the video SkSL body and the
/// control expression, and immutability through <see cref="SceneNode"/> freezing.
/// </summary>
public sealed class CustomNodeDataTests
{
    [Fact]
    public void ValidVideoData_PassesValidation()
    {
        CustomNodeData data = new(
            "out.rgb *= 1.0 + amount;",
            "In",
            [new CustomArg("amount", 0.5f)]);

        Assert.Null(CustomNodeRules.Validate(data, CustomNodeDomain.Video));
    }

    [Fact]
    public void ValidControlData_PassesValidation()
    {
        CustomNodeData data = new(
            "in * amount + bias",
            "in",
            [new CustomArg("amount", 1f), new CustomArg("bias", 0f)]);

        Assert.Null(CustomNodeRules.Validate(data, CustomNodeDomain.Control));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1abc")]
    [InlineData("a-b")]
    [InlineData("has space")]
    public void InvalidIdentifier_IsRejected(string name)
    {
        Assert.NotNull(CustomNodeRules.ValidateIdentifier(name));
    }

    [Fact]
    public void DuplicateArgNames_AreRejected()
    {
        CustomNodeData data = new("", "In",
            [new CustomArg("amount", 0f), new CustomArg("amount", 1f)]);

        string? error = CustomNodeRules.Validate(data, CustomNodeDomain.Video);

        Assert.NotNull(error);
        Assert.Contains("amount", error);
    }

    [Fact]
    public void InputNameCollidingWithArg_IsRejected()
    {
        CustomNodeData data = new("", "amount", [new CustomArg("amount", 0f)]);

        Assert.NotNull(CustomNodeRules.Validate(data, CustomNodeDomain.Control));
    }

    [Theory]
    [InlineData("out")]
    [InlineData("p")]
    [InlineData("main")]
    [InlineData("srcTex")]
    [InlineData("uResolution")]
    [InlineData("uTime")]
    [InlineData("arg0")]
    public void VideoReservedNames_AreRejected(string name)
    {
        CustomNodeData data = new("", name, []);

        Assert.NotNull(CustomNodeRules.Validate(data, CustomNodeDomain.Video));
    }

    [Theory]
    [InlineData("pi")]
    [InlineData("e")]
    [InlineData("sin")]
    [InlineData("clamp")]
    public void ControlReservedNames_AreRejected(string name)
    {
        CustomNodeData data = new("", name, []);

        Assert.NotNull(CustomNodeRules.Validate(data, CustomNodeDomain.Control));
    }

    [Fact]
    public void MoreThanEightArgs_IsRejected()
    {
        List<CustomArg> args = new();
        for (int i = 0; i < 9; i++)
            args.Add(new CustomArg($"a{i}", 0f));
        CustomNodeData data = new("", "In", args);

        Assert.NotNull(CustomNodeRules.Validate(data, CustomNodeDomain.Video));
    }

    [Fact]
    public void EightArgs_IsAccepted()
    {
        List<CustomArg> args = new();
        for (int i = 0; i < 8; i++)
            args.Add(new CustomArg($"a{i}", 0f));
        CustomNodeData data = new("", "In", args);

        Assert.Null(CustomNodeRules.Validate(data, CustomNodeDomain.Video));
    }

    [Fact]
    public void NonFiniteArgDefault_IsRejected()
    {
        CustomNodeData data = new("", "In", [new CustomArg("amount", float.NaN)]);

        Assert.NotNull(CustomNodeRules.Validate(data, CustomNodeDomain.Video));
    }

    [Fact]
    public void SceneNodeFreeze_CopiesCustomDataArgs()
    {
        List<CustomArg> mutable = [new CustomArg("amount", 0.5f)];
        SceneNode node = new(
            "n", NodeKind.Effect, "fx.custom", true, SceneNode.EmptyParams,
            Custom: new CustomNodeData("out.rgb *= amount;", "In", mutable));

        SceneGraph graph = SceneGraph.Create([node], []);

        mutable.Add(new CustomArg("added", 1f));

        CustomNodeData? frozen = graph.Nodes[0].Custom;
        Assert.NotNull(frozen);
        Assert.Single(frozen!.Args);
        Assert.IsAssignableFrom<ImmutableArray<CustomArg>>(frozen.Args);
    }

    [Fact]
    public void DefaultCustomData_IsValidForItsDomain()
    {
        CustomNodeData video = CustomNodeData.CreateDefault(CustomNodeDomain.Video);
        CustomNodeData control = CustomNodeData.CreateDefault(CustomNodeDomain.Control);

        Assert.Null(CustomNodeRules.Validate(video, CustomNodeDomain.Video));
        Assert.Null(CustomNodeRules.Validate(control, CustomNodeDomain.Control));
        Assert.Equal("in", control.InputName);
        Assert.True(CustomExpressionParseHelper.CanParse(control));
    }

    [Fact]
    public void CustomArgValues_UseSlotIdsArg0ToArg7()
    {
        Assert.Equal("arg0", CustomNodeRules.SlotIdOf(0));
        Assert.Equal("arg7", CustomNodeRules.SlotIdOf(7));
        Assert.Equal(-1, CustomNodeRules.SlotIndexOf("value"));
        Assert.Equal(3, CustomNodeRules.SlotIndexOf("arg3"));
    }
}

/// <summary>Bridges Core validation tests to the expression parser without adding a test-only production API.</summary>
internal static class CustomExpressionParseHelper
{
    public static bool CanParse(CustomNodeData data)
    {
        System.Collections.Generic.List<string> names = new();
        foreach (CustomArg arg in data.Args)
            names.Add(arg.Name);
        return OpenVJ.Core.Modulation.CustomExpression.TryParse(
            data.Code, data.InputName, names, out _, out _);
    }
}
