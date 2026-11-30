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
}
