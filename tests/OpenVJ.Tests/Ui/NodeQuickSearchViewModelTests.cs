using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Ui;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Ui;

/// <summary>
/// Unit tests for the organized node palette and <c>Tab</c> quick-search view-model.
/// </summary>
public sealed class NodeQuickSearchViewModelTests
{
    private static readonly IReadOnlyList<IEffect> Catalog = EffectCatalog.CreateAll(new DeclarationHost());

    [Fact]
    public void BuildEntries_IncludesSourcesCombineVisibleEffectsAndExcludesHiddenOrMerge()
    {
        IReadOnlyList<NodePaletteEntry> entries = NodeQuickSearchViewModel.BuildEntries(Catalog);

        Assert.Contains(entries, e => e.Kind == NodePaletteKind.Source && e.Id == "src.camera.1");
        Assert.Contains(entries, e => e.Kind == NodePaletteKind.Merge && e.Id == "core.merge");
        Assert.Contains(entries, e => e.Kind == NodePaletteKind.Output && e.Id == "core.output");
        Assert.Contains(entries, e => e.Kind == NodePaletteKind.Control
            && e.Id == ControlNodeCatalog.CombineId
            && e.ControlGroup == ControlMenuGroup.Featured);

        // Hidden asset stubs and core.merge must not duplicate into the Effects submenu.
        Assert.DoesNotContain(entries, e => e.Kind == NodePaletteKind.Effect && e.Id == "gen.image");
        Assert.DoesNotContain(entries, e => e.Kind == NodePaletteKind.Effect && e.Id == "gen.video_loop");
        Assert.DoesNotContain(entries, e => e.Kind == NodePaletteKind.Effect && e.Id == "core.merge");

        // Legacy 4 math ops sit in MathLegacy so the main Math menu stays uncluttered.
        Assert.Contains(entries, e => e.Id == ControlNodeCatalog.MathAddId && e.ControlGroup == ControlMenuGroup.MathLegacy);
        Assert.Contains(entries, e => e.Id == ControlNodeCatalog.MathId && e.ControlGroup == ControlMenuGroup.Math);
        Assert.Contains(entries, e => e.Id == ControlNodeCatalog.BeatId && e.ControlGroup == ControlMenuGroup.Sources);
        Assert.Contains(entries, e => e.Id == ControlNodeCatalog.SmoothId && e.ControlGroup == ControlMenuGroup.Processors);

        // Track 2 generators and priority-2 effects are visible and searchable in the palette.
        foreach (string track2Id in new[]
                 {
                     "gen.solid", "gen.checker", "gen.grid",
                     "fx.noise_displace", "fx.edge_detect", "fx.invert_threshold", "fx.chroma_key", "fx.crt",
                 })
        {
            Assert.Contains(entries, e => e.Kind == NodePaletteKind.Effect && e.Id == track2Id);
        }
    }

    [Fact]
    public void Query_RanksPrefixMatchesFirstAndMatchesRussianEnglishAndIds()
    {
        NodeQuickSearchViewModel vm = new();
        vm.Open(Catalog, 120, 240);

        Assert.True(vm.IsOpen);
        Assert.Equal(120, vm.TargetSceneX);
        Assert.Equal(240, vm.TargetSceneY);
        Assert.Equal(0, vm.SelectedIndex);

        vm.Query = "blur";
        Assert.False(vm.IsEmpty);
        Assert.Equal("fx.blur", vm.Results[0].Id); // exact title prefix "Blur" beats "Zoom Blur"

        vm.Query = "комбайн";
        Assert.Single(vm.Results);
        Assert.Equal(ControlNodeCatalog.CombineId, vm.Results[0].Id);

        vm.Query = "сигнал smooth";
        Assert.Contains(vm.Results, r => r.Id == ControlNodeCatalog.SmoothId);
    }

    [Fact]
    public void MoveSelection_WrapsCleanlyAndCloseClearsOpenState()
    {
        NodeQuickSearchViewModel vm = new();
        vm.Open(Catalog, 0, 0);
        vm.Query = "blur"; // Blur + Zoom Blur
        Assert.Equal(2, vm.Results.Count);
        Assert.Equal(0, vm.SelectedIndex);

        vm.MoveSelection(-1);
        Assert.Equal(1, vm.SelectedIndex);
        Assert.Equal("fx.zoom_blur", vm.SelectedEntry?.Id);

        vm.MoveSelection(1);
        Assert.Equal(0, vm.SelectedIndex);
        Assert.Equal("fx.blur", vm.SelectedEntry?.Id);

        vm.Query = "nonexistent_xyz";
        Assert.True(vm.IsEmpty);
        Assert.Equal(-1, vm.SelectedIndex);
        Assert.Null(vm.SelectedEntry);

        vm.Close();
        Assert.False(vm.IsOpen);
    }
}
