using OpenVJ.Core.Presets;
using OpenVJ.Core.Scene;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Scene;

/// <summary>
/// Output-node settings (resolution/FPS) are bank data: the engine never schedules the Output node, so these tests
/// pin the parsing, the clamping and the auto-resolution mapping the render loop relies on.
/// </summary>
public sealed class OutputNodeCatalogTests
{
    private static SceneGraph GraphWithOutput(params (string Id, float Value)[] settings)
    {
        Dictionary<string, ParamValue> parameters = new(StringComparer.Ordinal);
        foreach ((string id, float value) in settings)
            parameters[id] = value;

        return SceneGraph.Create(
            [new SceneNode("n_out", NodeKind.Output, OutputNodeCatalog.EffectId, Enabled: true, parameters)],
            []);
    }

    [Fact]
    public void Read_WithoutAnOutputNode_ReturnsTheAutoDefaults()
    {
        SceneGraph graph = SceneGraph.Create(
            [new SceneNode("n_cam", NodeKind.Source, "src.camera.1", Enabled: true, SceneNode.EmptyParams)],
            []);

        OutputSettings settings = OutputNodeCatalog.Read(graph);

        Assert.Equal(OutputSettings.Default, settings);
        Assert.Equal(new OutputSettings(0, 0, 0), settings);
        Assert.Equal((1600, 900), settings.Resolve(1600, 900));
        Assert.Equal(0, settings.FpsOrZero);
        Assert.Equal(0, settings.MonitorIndex);
    }

    [Fact]
    public void Read_ClampsOutOfRangeIndicesAndIgnoresNonFiniteValues()
    {
        Assert.Equal(new OutputSettings(4, 0), OutputNodeCatalog.Read(
            GraphWithOutput((OutputNodeCatalog.ResolutionParamId, 99f), (OutputNodeCatalog.FpsParamId, -3f))));

        Assert.Equal(OutputSettings.Default, OutputNodeCatalog.Read(
            GraphWithOutput((OutputNodeCatalog.ResolutionParamId, float.NaN), (OutputNodeCatalog.FpsParamId, float.PositiveInfinity))));
    }

    [Fact]
    public void Resolve_AutoFollowsTheViewportAndFixedIndicesUseStandardSizes()
    {
        Assert.Equal((1280, 720), new OutputSettings(1, 0).Resolve(1600, 900));
        Assert.Equal((1920, 1080), new OutputSettings(2, 0).Resolve(1600, 900));
        Assert.Equal((2560, 1440), new OutputSettings(3, 0).Resolve(1600, 900));
        Assert.Equal((3840, 2160), new OutputSettings(4, 0).Resolve(1600, 900));
        Assert.Equal((1600, 900), new OutputSettings(0, 0).Resolve(1600, 900));
    }

    [Fact]
    public void FpsOrZero_MapsTheDeclaredChoices()
    {
        Assert.Equal(0, new OutputSettings(0, 0).FpsOrZero);
        Assert.Equal(30, new OutputSettings(0, 1).FpsOrZero);
        Assert.Equal(60, new OutputSettings(0, 2).FpsOrZero);
        Assert.Equal(120, new OutputSettings(0, 3).FpsOrZero);
    }

    [Fact]
    public void Read_MonitorChoice_ReadsTheStoredIndexAndClampsToTheLastDisplay()
    {
        Assert.Equal(3, OutputNodeCatalog.Read(
            GraphWithOutput((OutputNodeCatalog.MonitorParamId, 3f))).MonitorIndex);

        Assert.Equal(8, OutputNodeCatalog.Read(
            GraphWithOutput((OutputNodeCatalog.MonitorParamId, 99f))).MonitorIndex);

        Assert.Equal(0, OutputNodeCatalog.Read(
            GraphWithOutput((OutputNodeCatalog.MonitorParamId, float.NaN))).MonitorIndex);
    }

    [Fact]
    public void DeclarationsAndLabels_MatchTheResolveAndFpsChoices()
    {
        Assert.Equal(OutputNodeCatalog.ResolutionLabels.Length - 1, (int)OutputNodeCatalog.Params[0].Max);
        Assert.Equal(OutputNodeCatalog.FpsLabels.Length - 1, (int)OutputNodeCatalog.Params[1].Max);
        Assert.Equal(OutputNodeCatalog.MonitorLabels.Length - 1, (int)OutputNodeCatalog.Params[2].Max);
        Assert.Same(OutputNodeCatalog.ResolutionLabels,
            OutputNodeCatalog.EnumLabels[OutputNodeCatalog.ResolutionParamId]);
        Assert.Same(OutputNodeCatalog.FpsLabels, OutputNodeCatalog.EnumLabels[OutputNodeCatalog.FpsParamId]);
        Assert.Same(OutputNodeCatalog.MonitorLabels, OutputNodeCatalog.EnumLabels[OutputNodeCatalog.MonitorParamId]);
    }

    [Fact]
    public void PresetRoundTrip_PreservesTheOutputSettings()
    {
        ScenePreset preset = new()
        {
            Id = "p",
            Title = "Output settings",
            Graph = GraphWithOutput(
                (OutputNodeCatalog.ResolutionParamId, 2f),
                (OutputNodeCatalog.FpsParamId, 1f),
                (OutputNodeCatalog.MonitorParamId, 3f)),
        };

        ScenePreset loaded = ScenePresetSerializer.Deserialize(ScenePresetSerializer.Serialize(preset));

        Assert.Equal(new OutputSettings(2, 1, 3), OutputNodeCatalog.Read(loaded.Graph));
    }
}
