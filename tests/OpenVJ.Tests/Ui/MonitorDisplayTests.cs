using OpenVJ.Core.Scene;
using OpenVJ.Desktop;
using Xunit;

namespace OpenVJ.Tests.Ui;

/// <summary>
/// The monitor setting's index mapping: the Output node stores 1-based display numbers (0 = off), while the
/// shell's screen list is indexed from zero; anything out of range means "no monitor".
/// </summary>
public sealed class MonitorDisplayTests
{
    [Fact]
    public void OffMapsToNoScreen()
        => Assert.Equal(-1, MonitorDisplay.Resolve(0, 2));

    [Fact]
    public void NegativeSettingMapsToNoScreen()
        => Assert.Equal(-1, MonitorDisplay.Resolve(-1, 2));

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    [InlineData(3, 2)]
    public void InRangeSettingMapsToItsZeroBasedScreen(int setting, int screen)
        => Assert.Equal(screen, MonitorDisplay.Resolve(setting, 3));

    [Fact]
    public void SettingPastTheScreenCountMapsToNoScreen()
        => Assert.Equal(-1, MonitorDisplay.Resolve(3, 2));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void NoScreensMapsEverySettingToNoScreen(int setting)
        => Assert.Equal(-1, MonitorDisplay.Resolve(setting, 0));

    [Fact]
    public void BuildLabels_NamesEachScreenAndMarksTheOwner()
    {
        MonitorLabel[] screens =
        [
            new("DISPLAY1", 1920, 1080, IsOwner: true),
            new("DISPLAY2", 2560, 1440, IsOwner: false),
        ];

        IReadOnlyList<string> labels = MonitorDisplay.BuildLabels(screens);

        Assert.Equal(OutputNodeCatalog.MonitorLabels.Length, labels.Count);
        Assert.Equal("Off", labels[0]);
        Assert.StartsWith("1: DISPLAY1 1920×1080", labels[1]);
        Assert.Contains("(окно программы)", labels[1]);
        Assert.Equal("2: DISPLAY2 2560×1440", labels[2]);
        for (int i = 3; i < labels.Count; i++)
            Assert.Equal("—", labels[i]);
    }

    [Fact]
    public void BuildLabels_EmptyNameFallsBackToTheDisplayNumber()
    {
        IReadOnlyList<string> labels = MonitorDisplay.BuildLabels([new MonitorLabel("", 1280, 720, IsOwner: false)]);

        Assert.Equal("Дисплей 1", labels[1]);
        Assert.Equal("—", labels[2]);
    }

    [Fact]
    public void BuildLabels_NoScreens_MarksEveryDisplayUnavailable()
    {
        IReadOnlyList<string> labels = MonitorDisplay.BuildLabels([]);

        Assert.Equal("Off", labels[0]);
        for (int i = 1; i < labels.Count; i++)
            Assert.Equal("—", labels[i]);
    }
}
