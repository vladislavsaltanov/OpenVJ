using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Ui;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Ui;

/// <summary>
/// Track 4 UI surface: the description text reaches the palette row, the node card tooltip and the inspector
/// (header line plus one tooltip per parameter). The catalog table itself is covered by the Windows-side
/// <c>EffectDescriptionTests</c>; here only the wiring is pinned.
/// </summary>
public sealed class NodeDescriptionUiTests
{
    private static readonly IReadOnlyList<IEffect> Catalog = EffectCatalog.CreateAll(new DeclarationHost());

    private static IEffect Effect(string id) => Catalog.Single(effect => effect.Id == id);

    [Fact]
    public void PaletteRow_ShowsTheCatalogDescription()
    {
        EffectItemViewModel item = new(Effect("fx.rgb_shift"), _ => { });

        Assert.False(string.IsNullOrWhiteSpace(item.Description));
        Assert.True(item.HasDescription);
        Assert.Contains(item.Description, item.ToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public void PaletteRow_KeepsTheDragHintWhenAnEffectDeclaresNoText()
    {
        EffectItemViewModel item = new(new TextlessEffect(), _ => { });

        Assert.Equal(string.Empty, item.Description);
        Assert.False(item.HasDescription);
        Assert.Equal("Перетащите в канвас: на кабель — врезка в цепь", item.ToolTip);
    }

    [Fact]
    public void NodeDescriptions_ResolveEveryNodeKind()
    {
        SceneNode camera = new("n_cam", NodeKind.Source, "src.camera.1", true, SceneNode.EmptyParams);
        SceneNode file = new("n_file", NodeKind.Source, "src.file:C:/clip.mp4", true, SceneNode.EmptyParams);
        SceneNode output = new("n_out", NodeKind.Output, "core.output", true, SceneNode.EmptyParams);
        SceneNode reroute = new("n_rr", NodeKind.Reroute, SceneGraph.RerouteEffectId, true, SceneNode.EmptyParams);
        SceneNode sine = new("n_sine", NodeKind.ControlSource, ControlNodeCatalog.SineId, true, SceneNode.EmptyParams);
        SceneNode effect = new("n_fx", NodeKind.Effect, "fx.rgb_shift", true, SceneNode.EmptyParams);

        Assert.Contains("Камера", NodeDescriptions.For(camera, _ => null), StringComparison.Ordinal);
        Assert.Contains("Видеофайл", NodeDescriptions.For(file, _ => null), StringComparison.Ordinal);
        Assert.Contains("Выход", NodeDescriptions.For(output, _ => null), StringComparison.Ordinal);
        Assert.Contains("перегиб", NodeDescriptions.For(reroute, _ => null), StringComparison.Ordinal);
        Assert.Equal(
            ControlNodeCatalog.TryGet(ControlNodeCatalog.SineId, out ControlNodeDescriptor desc) ? desc.Description : null,
            NodeDescriptions.For(sine, _ => null));
        Assert.Equal("effect text", NodeDescriptions.For(effect, id => id == "fx.rgb_shift" ? "effect text" : null));
        Assert.Equal(string.Empty, NodeDescriptions.For(effect, _ => null));
    }

    [Fact]
    public void Card_ToolTipIsTitlePlusDescription()
    {
        SceneNode node = new("n_fx", NodeKind.Effect, "fx.rgb_shift", true, SceneNode.EmptyParams);

        NodeViewModel described = new(0, node, "RGB Shift", true, _ => { }, _ => { }, description: "Разносит каналы");
        Assert.True(described.HasDescription);
        Assert.Equal("RGB Shift\nРазносит каналы", described.ToolTip);

        NodeViewModel bare = new(0, node, "RGB Shift", true, _ => { }, _ => { });
        Assert.False(bare.HasDescription);
        Assert.Equal("RGB Shift", bare.ToolTip);
    }

    [Fact]
    public void Inspector_HeaderAndParameterRows_CarryTheDeclaredText()
    {
        SceneNode node = new("n_fx", NodeKind.Effect, "fx.rgb_shift", true, SceneNode.EmptyParams);
        NodeViewModel card = new(0, node, "RGB Shift", true, _ => { }, _ => { }, description: "Разносит каналы");

        using NodeParamsViewModel inspector = new(card, Effect("fx.rgb_shift"), _ => { }, () => { });

        Assert.True(inspector.HasDescription);
        Assert.Equal("Разносит каналы", inspector.Description);

        ParamViewModel amount = inspector.Params.Single(parameter => parameter.Id == "amount");
        Assert.False(string.IsNullOrWhiteSpace(amount.Description));
        Assert.True(amount.HasDescription);
        Assert.Contains(amount.Description, amount.ToolTip, StringComparison.Ordinal);
        Assert.Contains("Двойной клик", amount.ToolTip, StringComparison.Ordinal);
        Assert.Contains(amount.Description, amount.SliderToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public void ParameterRow_WithoutText_KeepsTheResetHintOnly()
    {
        ParamViewModel bare = ParamViewModel.Create(
            0, 0, new EffectParam("amount", ParamType.Float, "Amount", 0.5f), SceneNode.EmptyParams, _ => { });

        Assert.Equal(string.Empty, bare.Description);
        Assert.False(bare.HasDescription);
        Assert.Equal("Двойной клик ЛКМ — сбросить по умолчанию", bare.ToolTip);
        Assert.DoesNotContain("null", bare.SliderToolTip, StringComparison.Ordinal);
    }

    private sealed class TextlessEffect : IEffect
    {
        public string Id => "fx.textless";

        public string Title => "Textless";

        public EffectCategory Category => EffectCategory.Stylize;

        public IReadOnlyList<EffectParam> Params => [];

        public IEffectInstance Create(IEffectHost host) => throw new NotSupportedException();
    }
}
