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

        // Media asset generators are visible in Track 3; core.merge stays outside Effects submenu.
        Assert.Contains(entries, e => e.Kind == NodePaletteKind.Effect && e.Id == "gen.image");
        Assert.Contains(entries, e => e.Kind == NodePaletteKind.Effect && e.Id == "gen.video_loop");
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

    [Theory]
    [InlineData("fill")]
    [InlineData("заливка")]
    [InlineData("черный")]
    [InlineData("color")]
    public void Query_FindsSolidColorByBilingualAliases(string query)
    {
        NodeQuickSearchViewModel vm = new();
        vm.Open(Catalog, 0, 0);
        vm.Query = query;

        Assert.Contains(vm.Results, entry => entry.Id == "gen.solid" && entry.Title == "Solid Color");
    }

    [Fact]
    public void BuildEntriesForInput_Video_IncludesConsumersAndExcludesSourcesGeneratorsAndControl()
    {
        IReadOnlyList<NodePaletteEntry> entries = NodeQuickSearchViewModel.BuildEntriesForInput(Catalog, PortKind.Video);

        Assert.Contains(entries, e => e.Id == "core.merge");
        Assert.Contains(entries, e => e.Id == "core.output");
        Assert.Contains(entries, e => e.Id == "fx.blur");
        Assert.Contains(entries, e => e.Id == "fx.rgb_shift");

        Assert.DoesNotContain(entries, e => e.Kind is NodePaletteKind.Source or NodePaletteKind.PickVideo);
        Assert.DoesNotContain(entries, e => e.Kind == NodePaletteKind.Control);
        Assert.DoesNotContain(entries, e => e.EffectCategory == EffectCategory.Generator);
    }

    [Fact]
    public void BuildEntriesForInput_Spectrum_IncludesOutputAudioReactBeatReactAndReroute()
    {
        IReadOnlyList<NodePaletteEntry> entries = NodeQuickSearchViewModel.BuildEntriesForInput(Catalog, PortKind.Spectrum);

        Assert.Equal(4, entries.Count);
        Assert.Contains(entries, e => e.Id == "core.output");
        Assert.Contains(entries, e => e.Id == ControlNodeCatalog.AudioReactId);
        Assert.Contains(entries, e => e.Id == ControlNodeCatalog.BeatReactId);
        Assert.Contains(entries, e => e.Id == SceneGraph.RerouteEffectId);
    }

    [Theory]
    [InlineData(PortKind.Scalar)]
    [InlineData(PortKind.Trigger)]
    public void BuildEntriesForInput_ScalarAndTrigger_PrioritizesControlNodesAndIncludesGenerators(PortKind kind)
    {
        IReadOnlyList<NodePaletteEntry> entries = NodeQuickSearchViewModel.BuildEntriesForInput(Catalog, kind);

        // Compatible control processors appear before Merge and Effects.
        int firstMergeOrEffect = -1;
        int lastNonLegacyControl = -1;
        for (int i = 0; i < entries.Count; i++)
        {
            NodePaletteEntry e = entries[i];
            if (e.Kind == NodePaletteKind.Control && e.ControlGroup != ControlMenuGroup.MathLegacy)
                lastNonLegacyControl = i;
            else if (firstMergeOrEffect < 0 && e.Kind is NodePaletteKind.Merge or NodePaletteKind.Effect)
                firstMergeOrEffect = i;
        }

        Assert.True(lastNonLegacyControl >= 0);
        Assert.True(firstMergeOrEffect > lastNonLegacyControl);

        // Compatible control nodes present; pure sources/spectrum-only/video-sources/output excluded.
        Assert.Contains(entries, e => e.Id == ControlNodeCatalog.CombineId);
        Assert.Contains(entries, e => e.Id == ControlNodeCatalog.SmoothId);
        Assert.Contains(entries, e => e.Id == ControlNodeCatalog.MathId);
        Assert.Contains(entries, e => e.Id == ControlNodeCatalog.GateId);
        Assert.Contains(entries, e => e.Id == ControlNodeCatalog.RandomId);
        Assert.Contains(entries, e => e.Id == "core.merge");
        Assert.Contains(entries, e => e.Id == "fx.blur");
        Assert.Contains(entries, e => e.Id == "gen.checker");
        Assert.Contains(entries, e => e.Id == "gen.plasma");

        Assert.DoesNotContain(entries, e => e.Kind is NodePaletteKind.Source or NodePaletteKind.PickVideo);
        Assert.DoesNotContain(entries, e => e.Kind == NodePaletteKind.Output);
        Assert.DoesNotContain(entries, e => e.Id == ControlNodeCatalog.AudioInId);
        Assert.DoesNotContain(entries, e => e.Id == ControlNodeCatalog.AudioReactId);
        Assert.DoesNotContain(entries, e => e.Id == ControlNodeCatalog.MidiInId);
        Assert.DoesNotContain(entries, e => e.Id == ControlNodeCatalog.ValueId);
        Assert.DoesNotContain(entries, e => e.Id == ControlNodeCatalog.BeatId);
    }

    [Fact]
    public void Open_WithoutFilter_ResetsPreviousPortKindFilter()
    {
        NodeQuickSearchViewModel vm = new();
        vm.Open(Catalog, 10, 20, PortKind.Spectrum);
        Assert.Equal(PortKind.Spectrum, vm.FilterInputKind);
        Assert.Equal(4, vm.Results.Count);
        Assert.Contains(vm.Results, e => e.Kind == NodePaletteKind.Reroute);

        vm.Close();
        Assert.Null(vm.FilterInputKind);

        vm.Open(Catalog, 10, 20, PortKind.Video);
        Assert.Equal(PortKind.Video, vm.FilterInputKind);

        // Re-opening without filter (Tab / + Узел) resets filter and restores full catalog.
        vm.Open(Catalog, 30, 40);
        Assert.Null(vm.FilterInputKind);
        Assert.Contains(vm.Results, e => e.Id == "src.camera.1");
        Assert.Contains(vm.Results, e => e.Id == "gen.solid");
        Assert.Contains(vm.Results, e => e.Id == "fx.math_add" && e.GroupLabel == "Математика");
        Assert.Contains(vm.Results, e => e.Id == "fx.masked_blend");
        Assert.Contains(vm.Results, e => e.Id == "fx.gradient_map");
        Assert.Contains(vm.Results, e => e.Id == "gen.voronoi");
        Assert.Contains(vm.Results, e => e.Id == "fx.polar_coords");
        Assert.DoesNotContain(vm.Results, e => e.Kind == NodePaletteKind.Effect && e.Id == "core.merge");

        vm.Query = "voronoi";
        Assert.Contains(vm.Results, e => e.Id == "gen.voronoi");
        vm.Query = "градиент";
        Assert.Contains(vm.Results, e => e.Id == "fx.gradient_map");
    }
}
