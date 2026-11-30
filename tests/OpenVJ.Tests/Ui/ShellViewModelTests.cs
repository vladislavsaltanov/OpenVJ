using OpenVJ.Desktop.Ui;
using Xunit;

namespace OpenVJ.Tests.Ui;

/// <summary>
/// Shell layout view-model tests: verifies palette collapse state and label toggling.
/// </summary>
public sealed class ShellViewModelTests
{
    [Fact]
    public void TogglePaletteCommand_TogglesCollapsedStateAndLabel()
    {
        ShellViewModel shell = new();
        Assert.False(shell.IsPaletteCollapsed);
        Assert.StartsWith("▾", shell.PaletteToggleLabel, StringComparison.Ordinal);

        shell.TogglePaletteCommand.Execute(null);
        Assert.True(shell.IsPaletteCollapsed);
        Assert.StartsWith("▸", shell.PaletteToggleLabel, StringComparison.Ordinal);

        shell.TogglePaletteCommand.Execute(null);
        Assert.False(shell.IsPaletteCollapsed);
        Assert.StartsWith("▾", shell.PaletteToggleLabel, StringComparison.Ordinal);
    }
}
