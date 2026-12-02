using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Scene;

/// <summary>
/// Dedicated math-node descriptors (Phase-1 remainder group A item 2): the four fixed operators are additive,
/// adjacent to <c>ctrl.math</c>, and carry only the constant-B parameter their evaluator reads.
/// </summary>
public sealed class ControlNodeCatalogTests
{
    public static TheoryData<string, string, float> MathNodes => new()
    {
        { ControlNodeCatalog.MathAddId, "Математика: Сложение", 0f },
        { ControlNodeCatalog.MathSubId, "Математика: Вычитание", 0f },
        { ControlNodeCatalog.MathMulId, "Математика: Умножение", 1f },
        { ControlNodeCatalog.MathDivId, "Математика: Деление", 1f },
    };

    [Theory]
    [MemberData(nameof(MathNodes))]
    public void DedicatedMathNodes_HaveExpectedPortsParamsAndDefaults(string id, string title, float defaultConstB)
    {
        Assert.True(ControlNodeCatalog.TryGet(id, out ControlNodeDescriptor descriptor));
        Assert.Equal(title, descriptor.Title);
        Assert.Equal(NodeKind.ControlProcessor, descriptor.Kind);

        Assert.Equal(2, descriptor.Inputs.Count);
        Assert.Equal(("a", "A", PortKind.Scalar),
            (descriptor.Inputs[0].Id, descriptor.Inputs[0].Title, descriptor.Inputs[0].Kind));
        Assert.Equal(("b", "B", PortKind.Scalar),
            (descriptor.Inputs[1].Id, descriptor.Inputs[1].Title, descriptor.Inputs[1].Kind));

        ControlPortDescriptor output = Assert.Single(descriptor.Outputs);
        Assert.Equal(("out", "Выход", PortKind.Scalar), (output.Id, output.Title, output.Kind));

        EffectParam constB = Assert.Single(descriptor.Params);
        Assert.Equal("constB", constB.Id);
        Assert.Equal(ParamType.Float, constB.Type);
        Assert.Equal("B (фикс.)", constB.Title);
        Assert.Equal(-4f, constB.Min);
        Assert.Equal(4f, constB.Max);
        Assert.Equal(0.05f, constB.Step);
        Assert.Equal(defaultConstB, Assert.IsType<float>(constB.Default));

        IReadOnlyDictionary<string, ParamValue> defaults = ControlNodeCatalog.DefaultParamsFor(id);
        Assert.True(defaults.TryGetValue("constB", out ParamValue value));
        Assert.Equal(defaultConstB, value.X);
    }

    [Fact]
    public void DedicatedMathNodes_AreConsecutiveImmediatelyBeforeTheMultiOpNode()
    {
        string[] ids = ControlNodeCatalog.All.Select(descriptor => descriptor.Id).ToArray();
        int math = Array.IndexOf(ids, ControlNodeCatalog.MathId);

        Assert.True(math >= 4, "ctrl.math must follow its four dedicated nodes");
        Assert.Equal(
            new[]
            {
                ControlNodeCatalog.MathAddId,
                ControlNodeCatalog.MathSubId,
                ControlNodeCatalog.MathMulId,
                ControlNodeCatalog.MathDivId,
            },
            ids[(math - 4)..math]);
    }

    [Theory]
    [InlineData(ControlNodeCatalog.AudioInId, NodeKind.ControlSource, 0, 2)]
    [InlineData(ControlNodeCatalog.AudioExtractId, NodeKind.ControlProcessor, 1, 2)]
    [InlineData(ControlNodeCatalog.ValueId, NodeKind.ControlSource, 0, 1)]
    [InlineData(ControlNodeCatalog.BeatId, NodeKind.ControlSource, 0, 3)]
    [InlineData(ControlNodeCatalog.SmoothId, NodeKind.ControlProcessor, 1, 1)]
    [InlineData(ControlNodeCatalog.GateId, NodeKind.ControlProcessor, 1, 2)]
    [InlineData(ControlNodeCatalog.SwitchId, NodeKind.ControlProcessor, 3, 1)]
    [InlineData(ControlNodeCatalog.CombineId, NodeKind.ControlProcessor, 4, 2)]
    public void Stage2ControlNodes_ExposeExpectedKindAndPortCounts(
        string id, NodeKind kind, int inputs, int outputs)
    {
        Assert.True(ControlNodeCatalog.TryGet(id, out ControlNodeDescriptor descriptor));
        Assert.Equal(kind, descriptor.Kind);
        Assert.Equal(inputs, descriptor.Inputs.Count);
        Assert.Equal(outputs, descriptor.Outputs.Count);
        Assert.NotEmpty(descriptor.Params);
    }

    [Fact]
    public void AudioExtract_DefaultsToFromNodeMode_AndAudioInReflectsOsLabel()
    {
        Assert.True(ControlNodeCatalog.TryGet(ControlNodeCatalog.AudioInId, out ControlNodeDescriptor audioIn));
        Assert.Equal("Аудио вход (ОС)", audioIn.Title);

        Assert.True(ControlNodeCatalog.TryGet(ControlNodeCatalog.AudioExtractId, out ControlNodeDescriptor extract));
        Assert.Equal("Извлечь аудио", extract.Title);
        Assert.Equal(PortKind.Spectrum, extract.Inputs[0].Kind);
        IReadOnlyDictionary<string, ParamValue> defaults = ControlNodeCatalog.DefaultParamsFor(ControlNodeCatalog.AudioExtractId);
        Assert.Equal(0f, defaults["sourceMode"].X);
    }
}
