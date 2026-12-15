using System;
using System.Collections.Generic;
using System.Linq;
using OpenVJ.Effects;
using OpenVJ.Effects.Catalog;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Effects;

/// <summary>
/// Track 4 description contract: every shipped catalog entry explains itself, and every user-facing parameter has
/// text. <see cref="EffectDescriptions.Apply"/> is fail-fast, so these tests mostly pin the shape of the table —
/// a new effect or parameter without text must break here, not ship as an empty tooltip.
/// </summary>
public sealed class EffectDescriptionTests
{
    private static readonly IEffectHost StubHost = new CompilingEffectHost();

    /// <summary>Minimal valid pass source: the declaration only checks that the child slot exists.</summary>
    private const string NoopSkSl = "uniform shader srcTex; half4 main(float2 p) { return srcTex.eval(p); }";

    private static IReadOnlyList<IEffect> CreateCatalog() => EffectCatalog.CreateAll(StubHost);

    [Fact]
    public void EveryCatalogEntry_HasANonEmptyDescription()
    {
        IReadOnlyList<IEffect> catalog = CreateCatalog();

        Assert.Equal(106, catalog.Count);
        Assert.All(catalog, effect =>
        {
            Assert.False(string.IsNullOrWhiteSpace(effect.Description), effect.Id);
            Assert.True(EffectDescriptions.Contains(effect.Id), effect.Id);
        });
    }

    [Fact]
    public void EveryUserParameter_HasANonEmptyDescription()
    {
        IReadOnlyList<IEffect> catalog = CreateCatalog();

        foreach (IEffect effect in catalog)
        {
            foreach (EffectParam parameter in effect.Params)
            {
                if (parameter.AutoDriven)
                {
                    // Engine-written uniforms are never shown in the UI, so they carry no text by design.
                    Assert.Null(parameter.Description);
                    continue;
                }

                Assert.False(string.IsNullOrWhiteSpace(parameter.Description),
                    $"{effect.Id}.{parameter.Id}");
            }
        }
    }

    [Fact]
    public void DescriptionText_IsRussianAndNeverTouchesTheDeclaration()
    {
        IReadOnlyList<IEffect> catalog = CreateCatalog();
        IEffect rgbShift = catalog.Single(effect => effect.Id == "fx.rgb_shift");
        EffectParam amount = rgbShift.Params.Single(parameter => parameter.Id == "amount");

        Assert.Contains("канал", rgbShift.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("amount", amount.Id);
        Assert.Equal("Amount", amount.Title);
        Assert.Equal(0f, amount.Min);
        Assert.Equal(0.05f, amount.Max);
        Assert.Equal(0.001f, amount.Step);
    }

    [Fact]
    public void Apply_ThrowsForAnEffectWithoutAnEntry()
    {
        IEffect unknown = new SkSlEffect(
            "fx.not_in_the_table",
            "Unknown",
            EffectCategory.Stylize,
            NoopSkSl,
            []);

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(
            () => EffectDescriptions.Apply(unknown));

        Assert.Contains("fx.not_in_the_table", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Apply_ThrowsWhenAParameterHasNoText()
    {
        // The table knows fx.rgb_shift, but this declaration adds a parameter nobody described.
        IEffect declared = CreateCatalog().Single(effect => effect.Id == "fx.rgb_shift");
        IEffect stripped = new SkSlEffect(
            declared.Id,
            declared.Title,
            declared.Category,
            NoopSkSl,
            [
                new EffectParam("amount", ParamType.Float, "Amount", 0.01f),
                new EffectParam("angle", ParamType.Float, "Angle", 0f),
                new EffectParam("splitMode", ParamType.Enum, "Split Mode", 0, 0f, 1f, 1f),
                new EffectParam("mystery", ParamType.Float, "Mystery", 0f),
            ]);

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(
            () => EffectDescriptions.Apply(stripped));

        Assert.Contains("mystery", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Apply_ThrowsForATableKeyThatNamesNoDeclaredParameter()
    {
        IEffect declared = CreateCatalog().Single(effect => effect.Id == "fx.rgb_shift");
        IEffect narrowed = new SkSlEffect(
            declared.Id,
            declared.Title,
            declared.Category,
            NoopSkSl,
            [new EffectParam("amount", ParamType.Float, "Amount", 0.01f)]);

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(
            () => EffectDescriptions.Apply(narrowed));

        Assert.Contains("angle", error.Message, StringComparison.Ordinal);
    }
}
