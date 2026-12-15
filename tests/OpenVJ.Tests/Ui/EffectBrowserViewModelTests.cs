using OpenVJ.Effects;
using OpenVJ.Desktop.Ui;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Ui;

/// <summary>
/// Palette logic (mockup requirement 1): the rows come from the shipped catalog, the search is a case-insensitive
/// title substring, the tabs filter and "+" announces the declaration to add. No Avalonia control is instantiated.
/// </summary>
public sealed class EffectBrowserViewModelTests
{
    private static readonly IReadOnlyList<IEffect> Catalog = EffectCatalog.CreateAll(new DeclarationHost());
    private static readonly IReadOnlyList<IEffect> VisibleCatalog = Catalog.Where(effect => effect.IsVisible).ToArray();

    private static EffectBrowserViewModel Loaded()
    {
        EffectBrowserViewModel browser = new();
        browser.Load(Catalog);
        return browser;
    }

    [Fact]
    public void Load_PopulatesEveryVisibleCatalogEntryWithItsRealTitle()
    {
        EffectBrowserViewModel browser = Loaded();

        Assert.Equal(VisibleCatalog.Count, browser.All.Count);
        Assert.Equal(VisibleCatalog.Count, browser.Visible.Count);
        for (int i = 0; i < VisibleCatalog.Count; i++)
        {
            Assert.Equal(VisibleCatalog[i].Title, browser.Visible[i].Title);
            Assert.Equal(VisibleCatalog[i].Id, browser.Visible[i].Id);
        }
    }

    [Fact]
    public void Load_IncludesAllCatalogEffectsIncludingImageAndVideoLoop()
    {
        EffectBrowserViewModel browser = Loaded();

        Assert.Equal(105, browser.All.Count);
        Assert.Equal(105, browser.Visible.Count);
        Assert.Contains(browser.All, item => item.Id == "gen.image");
        Assert.Contains(browser.All, item => item.Id == "gen.video_loop");
        foreach (string track2Id in new[]
                 {
                     "gen.solid", "gen.checker", "gen.grid",
                     "fx.noise_displace", "fx.edge_detect", "fx.invert_threshold", "fx.chroma_key", "fx.crt",
                     "fx.math_add", "fx.math_smoothstep", "fx.image_remap", "fx.masked_blend", "fx.displace",
                     "fx.channel_extract", "fx.channel_combine", "fx.channel_swizzle",
                     "fx.color_mask", "fx.replace_color",
                     "fx.gradient_map", "gen.fbm_noise", "gen.simple_noise", "gen.voronoi", "gen.sdf_shape",
                     "fx.polar_coords", "fx.tile_offset", "fx.twirl", "fx.spherize", "fx.radial_shear",
                 })
        {
            Assert.Contains(browser.All, item => item.Id == track2Id);
        }

        EffectCategoryChipViewModel mathChip =
            browser.Categories.Single(chip => chip.Category == EffectCategory.Math);
        mathChip.SelectCommand.Execute(null);
        Assert.Equal(32, browser.Visible.Count);
        Assert.All(browser.Visible, item => Assert.Equal(EffectCategory.Math, item.Category));
        browser.Categories[0].SelectCommand.Execute(null);

        browser.SearchText = "Image";
        Assert.Contains(browser.Visible, item => item.Id == "gen.image");
        browser.SearchText = "Video";
        Assert.Contains(browser.Visible, item => item.Id == "gen.video_loop");
        browser.SearchText = string.Empty;
        EffectCategoryChipViewModel generators =
            browser.Categories.Single(chip => chip.Category == EffectCategory.Generator);
        generators.SelectCommand.Execute(null);

        Assert.Contains(browser.Visible, item => item.Id == "gen.image");
        Assert.Contains(browser.Visible, item => item.Id == "gen.video_loop");
    }

    [Fact]
    public void Search_FiltersByTitleSubstringIgnoringCase()
    {
        EffectBrowserViewModel browser = Loaded();
        browser.SearchText = "glitch";
        int lower = browser.Visible.Count;
        Assert.True(lower > 0);
        Assert.Contains(browser.Visible, item => item.Title == "Block Glitch");
        Assert.DoesNotContain(browser.Visible, item => item.Title == "RGB Shift");

        browser.SearchText = "GLITCH";
        Assert.Equal(lower, browser.Visible.Count);
    }

    [Fact]
    public void Search_NoMatch_EmptiesTheListAndFlagsIt()
    {
        EffectBrowserViewModel browser = Loaded();
        browser.SearchText = "no such effect";

        Assert.Empty(browser.Visible);
        Assert.True(browser.IsEmpty);
    }

    [Fact]
    public void ClearingTheSearch_RestoresEveryRow()
    {
        EffectBrowserViewModel browser = Loaded();
        browser.SearchText = "glitch";
        browser.SearchText = string.Empty;

        Assert.Equal(VisibleCatalog.Count, browser.Visible.Count);
    }

    [Fact]
    public void FavouriteToggle_ChangesTheGlyphAndFiltersTheFavouritesTab()
    {
        EffectBrowserViewModel browser = Loaded();
        EffectItemViewModel row = browser.Visible[3];
        Assert.Equal("\u2606", row.StarGlyph);

        row.ToggleFavouriteCommand.Execute(null);
        Assert.True(row.IsFavourite);
        Assert.Equal("\u2605", row.StarGlyph);

        browser.FavouritesOnly = true;
        Assert.False(browser.IsAllTab);
        EffectItemViewModel only = Assert.Single(browser.Visible);
        Assert.Same(row, only);

        row.ToggleFavouriteCommand.Execute(null);
        Assert.Empty(browser.Visible);

        browser.FavouritesOnly = false;
        Assert.True(browser.IsAllTab);
        Assert.Equal(VisibleCatalog.Count, browser.Visible.Count);
    }

    [Fact]
    public void CategoryChips_FilterOnePackAndTheAllChipRestoresEveryRow()
    {
        EffectBrowserViewModel browser = Loaded();
        EffectCategoryChipViewModel all = browser.Categories.Single(chip => chip.Category is null);
        EffectCategoryChipViewModel generators =
            browser.Categories.Single(chip => chip.Category == EffectCategory.Generator);

        Assert.True(all.IsActive);
        Assert.False(generators.IsActive);

        generators.SelectCommand.Execute(null);

        Assert.True(generators.IsActive);
        Assert.False(all.IsActive);
        Assert.Equal(EffectCategory.Generator, browser.Category);
        Assert.NotEmpty(browser.Visible);
        Assert.All(browser.Visible, row => Assert.Equal(EffectCategory.Generator, row.Category));

        all.SelectCommand.Execute(null);

        Assert.True(all.IsActive);
        Assert.Null(browser.Category);
        Assert.Equal(VisibleCatalog.Count, browser.Visible.Count);
    }

    [Fact]
    public void SearchAndFavourites_Compose()
    {
        EffectBrowserViewModel browser = Loaded();
        EffectItemViewModel glitch = browser.Visible.First(item => item.Title == "Block Glitch");
        glitch.IsFavourite = true;

        browser.FavouritesOnly = true;
        browser.SearchText = "block";

        Assert.Same(glitch, Assert.Single(browser.Visible));

        browser.SearchText = "rgb";
        Assert.Empty(browser.Visible);
    }

    [Fact]
    public void AddCommand_AnnouncesTheCatalogEntry()
    {
        EffectBrowserViewModel browser = Loaded();
        IEffect? added = null;
        browser.AddRequested += effect => added = effect;

        EffectItemViewModel row = browser.Visible[0];
        row.AddCommand.Execute(null);

        Assert.Same(row.Effect, added);
    }

    [Theory]
    [InlineData("fill")]
    [InlineData("заливка")]
    [InlineData("solid color")]
    [InlineData("gen.solid")]
    public void Search_MatchesGeneratorAliasesAndIds(string query)
    {
        EffectBrowserViewModel browser = Loaded();
        browser.SearchText = query;

        Assert.Contains(browser.Visible, item => item.Id == "gen.solid" && item.Title == "Solid Color");
    }
}

/// <summary>Declarations only: nothing here compiles a shader, so a throwing compiler is the honest stub.</summary>
internal sealed class DeclarationHost : IEffectHost
{
    public string ResolveAssetPath(string relativePath) => relativePath;

    public void Log(string message)
    {
    }

    public bool SupportsShaderLanguage(ShaderLanguage language) => true;

    public ICompiledShader CompileShader(string source, ShaderLanguage language, ReadOnlySpan<UniformField> layout)
        => throw new NotSupportedException("the palette reads declarations, it never builds an instance");

    public GpuTextureRef CreateTexture(int width, int height, TexturePixelFormat format) => default;
    public void ReleaseTexture(GpuTextureRef texture) { }
}
