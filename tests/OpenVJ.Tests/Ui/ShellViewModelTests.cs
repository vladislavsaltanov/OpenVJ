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

    [Fact]
    public void AudioMonitor_MuteVolumeAndVuTelemetry_UpdatePropertiesAndNotify()
    {
        ShellViewModel shell = new();
        (float Vol, bool Muted)? lastEvent = null;
        shell.AudioMonitorChanged += (v, m) => lastEvent = (v, m);

        Assert.Equal(1.0d, shell.AudioVolume);
        Assert.False(shell.IsAudioMuted);
        Assert.Equal("🔊 Звук", shell.AudioMuteLabel);
        Assert.Equal("100%", shell.AudioVolumeText);
        Assert.Equal("—", shell.OutputAudioDbText);

        shell.ToggleAudioMuteCommand.Execute(null);
        Assert.True(shell.IsAudioMuted);
        Assert.Equal("🔇 Без звука", shell.AudioMuteLabel);
        Assert.Equal("MUTE", shell.AudioVolumeText);
        Assert.Equal((1.0f, true), lastEvent);

        shell.AudioVolume = 0.5d;
        shell.ToggleAudioMuteCommand.Execute(null);
        Assert.False(shell.IsAudioMuted);
        Assert.Equal("50%", shell.AudioVolumeText);
        Assert.Equal((0.5f, false), lastEvent);

        shell.UpdateOutputAudio(0.6f, -12f);
        Assert.Equal(0.6d, shell.OutputAudioLevel, precision: 3);
        Assert.True(shell.OutputAudioMeterWidth > 0d);
        Assert.Equal("-12 dB", shell.OutputAudioDbText);
    }
}
