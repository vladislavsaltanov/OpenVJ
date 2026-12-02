using OpenVJ.Control.Commands;
using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Ui;
using OpenVJ.Plugin.Contract;
using Xunit;

namespace OpenVJ.Tests.Ui;

/// <summary>
/// Pure HSV/RGB/HEX conversions, boundary parsing, and ParamViewModel bidirectional color sync tests.
/// </summary>
public sealed class ColorPickerTests
{
    [Theory]
    [InlineData(0d, 1d, 1d, 1f, 0f, 0f)]
    [InlineData(120d, 1d, 1d, 0f, 1f, 0f)]
    [InlineData(240d, 1d, 1d, 0f, 0f, 1f)]
    [InlineData(180d, 0d, 0d, 0f, 0f, 0f)]
    [InlineData(210d, 0d, 1d, 1f, 1f, 1f)]
    public void HsvToRgb_ProducesExpectedNormalizedRgb(
        double hue, double sat, double val, float expectedR, float expectedG, float expectedB)
    {
        (float r, float g, float b) = ColorMath.HsvToRgb(hue, sat, val);
        Assert.Equal(expectedR, r, 4);
        Assert.Equal(expectedG, g, 4);
        Assert.Equal(expectedB, b, 4);
    }

    [Fact]
    public void RgbToHsv_PreservesFallbackHueOnBlackAndGrayscale()
    {
        (double hueBlack, double satBlack, double valBlack) = ColorMath.RgbToHsv(0f, 0f, 0f, fallbackHue: 215d);
        Assert.Equal(215d, hueBlack, 4);
        Assert.Equal(0d, satBlack, 4);
        Assert.Equal(0d, valBlack, 4);

        (double hueGray, double satGray, double valGray) = ColorMath.RgbToHsv(0.5f, 0.5f, 0.5f, fallbackHue: 142d);
        Assert.Equal(142d, hueGray, 4);
        Assert.Equal(0d, satGray, 4);
        Assert.Equal(0.5d, valGray, 4);
    }

    [Theory]
    [InlineData("#000000", 0f, 0f, 0f, 1f)]
    [InlineData("#FFFFFF", 1f, 1f, 1f, 1f)]
    [InlineData("ff0080", 1f, 0f, 0.50196f, 1f)]
    [InlineData("#11223344", 0x11 / 255f, 0x22 / 255f, 0x33 / 255f, 0x44 / 255f)]
    [InlineData("#0f8", 0f, 1f, 0x88 / 255f, 1f)]
    [InlineData("#0f84", 0f, 1f, 0x88 / 255f, 0x44 / 255f)]
    public void TryParseColor_AcceptsShortAndLongHexFormats(
        string hex, float r, float g, float b, float a)
    {
        Assert.True(ColorMath.TryParseColor(hex, out float pr, out float pg, out float pb, out float pa));
        Assert.Equal(r, pr, 3);
        Assert.Equal(g, pg, 3);
        Assert.Equal(b, pb, 3);
        Assert.Equal(a, pa, 3);
    }

    [Fact]
    public void FormatHex_OmitsAlphaWhenOpaqueAndEmitsEightDigitsWhenTranslucent()
    {
        Assert.Equal("#000000", ColorMath.FormatHex(0f, 0f, 0f, 1f));
        Assert.Equal("#FF800080", ColorMath.FormatHex(1f, 128f / 255f, 0f, 128f / 255f));
    }

    [Fact]
    public void ColorParamViewModel_SyncsBidirectionallyBetweenPickerChannelsAndComponents()
    {
        List<FrameCommand> sent = new();
        ParamViewModel param = ParamViewModel.Create(2, 6,
            new EffectParam("color", ParamType.Color, "Color", new ParamValue(0f, 0f, 0f, 1f)),
            SceneNode.EmptyParams, cmd => sent.Add(cmd));

        Assert.True(param.ShowColor);
        Assert.False(param.ShowVector);
        Assert.Equal(0f, param.ColorR);
        Assert.Equal(1f, param.ColorA);

        // Changing ColorR from visual picker updates Component[0].Text and sends SetParam slot+0.
        param.ColorR = 0.75f;
        Assert.Equal("0.75", param.Components[0].Text);
        Assert.Single(sent);
        Assert.Equal(6, sent[0].ParamIndex);
        Assert.Equal(0.75f, sent[0].Value, 4);

        // Setting identical black/zero value does not emit redundant commands.
        param.ColorG = 0f;
        Assert.Single(sent);

        // Typing into Component[2].Text (with comma) raises ColorB property notification and sends SetParam slot+2.
        List<string> notified = new();
        param.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
                notified.Add(e.PropertyName);
        };
        param.Components[2].Text = "0,5";
        Assert.Equal(0.5f, param.ColorB, 4);
        Assert.Contains(nameof(ParamViewModel.ColorB), notified);
        Assert.Equal(2, sent.Count);
        Assert.Equal(8, sent[1].ParamIndex);
    }
}
