using Microsoft.Extensions.Time.Testing;
using OpenVJ.Control.Banks;
using OpenVJ.Desktop;
using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Rendering;
using OpenVJ.Desktop.Ui;
using OpenVJ.Effects;
using OpenVJ.Plugin.Contract;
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
    public void SelectingRecordingPreset_KeepsSelectionAndOptionsInstance()
    {
        ShellViewModel shell = new();
        shell.LoadFfmpegSettings(new FfmpegSettings());
        IReadOnlyList<string> optionsBefore = shell.RecordingPresetOptions;
        Assert.Equal(5, optionsBefore.Count);

        // Index 1 is "High quality 4K60": applying it round-trips through LoadFfmpegSettings,
        // which must not replace the options list — a new ItemsSource instance resets the
        // ComboBox selection to the first entry while the fields show the chosen preset.
        shell.SelectedRecordingPresetIndex = 1;

        Assert.Equal(1, shell.SelectedRecordingPresetIndex);
        Assert.Same(optionsBefore, shell.RecordingPresetOptions);
        FfmpegSettings applied = shell.CaptureFfmpegSettings();
        Assert.Equal("hevc_nvenc", applied.VideoCodec);
        Assert.Equal("mkv", applied.Container);
        Assert.Equal(3840, applied.RecordWidth);
        Assert.Equal(2160, applied.RecordHeight);
    }

    [Fact]
    public void LosslessNvencPreset_AppliesAndRecordDirectorySurvivesPresetApply()
    {
        ShellViewModel shell = new();
        shell.LoadFfmpegSettings(new FfmpegSettings { RecordDirectory = @"D:\rec" });
        Assert.Equal(@"D:\rec", shell.RecordDirectoryText);
        Assert.Contains("Near-lossless NVENC", shell.RecordingPresetOptions);

        int nvencIndex = -1;
        for (int i = 0; i < shell.RecordingPresetOptions.Count; i++)
        {
            if (shell.RecordingPresetOptions[i] == "Near-lossless NVENC")
                nvencIndex = i;
        }
        Assert.True(nvencIndex >= 0);
        shell.SelectedRecordingPresetIndex = nvencIndex;

        FfmpegSettings applied = shell.CaptureFfmpegSettings();
        Assert.Equal("h264_nvenc", applied.VideoCodec);
        Assert.Equal("yuv420p", applied.PixelFormat);
        Assert.Equal("flac", applied.AudioCodec);
        Assert.Equal(@"D:\rec", applied.RecordDirectory);

        shell.RecordDirectoryText = @"E:\takes";
        Assert.Equal(@"E:\takes", shell.CaptureFfmpegSettings().RecordDirectory);
        Assert.Equal(@"E:\takes", ViewportSession.RecordingFolderFor(shell.CaptureFfmpegSettings().RecordDirectory));
        Assert.Equal(@"D:\rec", ViewportSession.RecordingFolderFor(@"  D:\rec  "));
        string videosFolder = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        string expectedFallback = videosFolder.Length == 0 ? Path.GetTempPath() : videosFolder;
        Assert.Equal(expectedFallback, ViewportSession.RecordingFolderFor(" "));
        Assert.Equal(expectedFallback, ViewportSession.RecordingFolderFor(null));
    }

    [Fact]
    public void AudioMonitor_MuteVolumeAndVuTelemetry_UpdatePropertiesAndNotify()
    {
        ShellViewModel shell = new();
        (float Vol, bool Muted)? lastEvent = null;
        shell.AudioMonitorChanged += (v, m) => lastEvent = (v, m);

        Assert.Equal(1.0d, shell.AudioVolume);
        Assert.False(shell.IsAudioMuted);
        Assert.Equal("Звук", shell.AudioMuteLabel);
        Assert.Equal("100%", shell.AudioVolumeText);
        Assert.Equal("—", shell.OutputAudioDbText);

        shell.ToggleAudioMuteCommand.Execute(null);
        Assert.True(shell.IsAudioMuted);
        Assert.Equal("Без звука", shell.AudioMuteLabel);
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

    [Fact]
    public void UndoRedo_IsIndependentPerDeck_AndReversesPresetLoadsAndClosesDeletedInspector()
    {
        FakeTimeProvider time = new();
        ShellViewModel shell = new(time);
        IReadOnlyList<IEffect> catalog = EffectCatalog.CreateAll(new DeclarationHost());
        shell.LoadCatalog(catalog);

        SceneGraph deckAGraph = SceneRenderer.DefaultScene;
        SceneGraph deckBGraph = SceneRenderer.ReferenceScene;
        shell.DeckGraphProvider = deck => deck == Deck.B ? deckBGraph : deckAGraph;
        shell.LoadScene(deckAGraph);

        Assert.False(shell.CanUndo);
        Assert.False(shell.CanRedo);

        // Add an effect on Deck A, open its inspector, then Undo -> inspector closes cleanly.
        IEffect blur = catalog.Single(e => e.Id == "fx.blur");
        shell.Nodes.AddEffect(blur);
        NodeViewModel added = shell.Nodes.Nodes.Single(n => n.EffectId == "fx.blur");
        shell.Nodes.Select(added);
        shell.Nodes.OpenParams(added);
        Assert.True(shell.Nodes.IsParamsOpen);
        Assert.True(shell.CanUndo);

        // Switch to Deck B: its own history starts clean without Deck A's Undo stack.
        shell.Transport.DeckBCommand.Execute(null);
        Assert.False(shell.CanUndo);
        shell.Nodes.AddControlNode(ControlNodeCatalog.SineId, 50, 50);
        Assert.True(shell.CanUndo);

        // Switch back to Deck A: Deck A still has its Undo step; Undo closes the deleted node's inspector.
        shell.Transport.DeckACommand.Execute(null);
        Assert.True(shell.CanUndo);
        Assert.True(shell.Undo());
        Assert.False(shell.Nodes.IsParamsOpen);
        Assert.Null(shell.Nodes.Selected);
        Assert.DoesNotContain(shell.Nodes.Graph.Nodes, n => n.EffectId == "fx.blur");

        // Redo restores the node cleanly.
        Assert.True(shell.Redo());
        Assert.Contains(shell.Nodes.Graph.Nodes, n => n.EffectId == "fx.blur");

        // Preset load is reversible via Undo.
        shell.LoadScene(SceneRenderer.ReferenceScene, recordInHistory: true);
        Assert.True(shell.CanUndo);
        Assert.True(shell.Undo());
        Assert.Contains(shell.Nodes.Graph.Nodes, n => n.EffectId == "fx.blur");
    }

    [Fact]
    public void GesturesAndMergeKey_CollapseDragAndRapidSliderNudges()
    {
        FakeTimeProvider time = new();
        ShellViewModel shell = new(time);
        IReadOnlyList<IEffect> catalog = EffectCatalog.CreateAll(new DeclarationHost());
        shell.LoadCatalog(catalog);
        shell.LoadScene(SceneRenderer.DefaultScene);

        // 1. Node drag -> single Undo step.
        NodeViewModel dither = shell.Nodes.Nodes.Single(n => n.InstanceId == "n_dither");
        double startX = dither.X;
        double startY = dither.Y;
        shell.Nodes.BeginDrag(dither, startX, startY);
        shell.Nodes.DragTo(startX + 40, startY + 20);
        shell.Nodes.DragTo(startX + 120, startY + 60);
        shell.Nodes.EndDrag(startX + 120, startY + 60);

        Assert.True(shell.CanUndo);
        Assert.True(shell.Undo());
        Assert.Equal(startX, shell.Nodes.Nodes.Single(n => n.InstanceId == "n_dither").X, 1);
        Assert.False(shell.CanUndo);

        // 2. Continuous slider gesture -> single Undo step even across multiple updates.
        shell.Nodes.OpenParams(shell.Nodes.Nodes.Single(n => n.InstanceId == "n_dither"));
        ParamViewModel param = shell.Nodes.Params!.Params.First(p => p.ShowSlider);
        double initialVal = param.Value;
        shell.Nodes.Params.BeginGesture("Slider");
        param.Value = 0.25;
        time.Advance(TimeSpan.FromMilliseconds(300));
        param.Value = 0.85;
        shell.Nodes.Params.CommitGesture("Slider");
        Assert.Equal(0.85f, shell.Nodes.Graph.Nodes.Single(n => n.InstanceId == "n_dither").Params[param.Id].X, 3);

        // 3. Rapid nudges within 500 ms coalesce into 1 step via MergeKey.
        time.Advance(TimeSpan.FromSeconds(1));
        param.Value = 0.40;
        time.Advance(TimeSpan.FromMilliseconds(150));
        param.Value = 0.55;

        // Undo 1 reverts rapid nudges back to 0.85; Undo 2 reverts slider gesture back to initialVal.
        Assert.True(shell.Undo());
        Assert.Equal(0.85f, shell.Nodes.Graph.Nodes.Single(n => n.InstanceId == "n_dither").Params[param.Id].X, 3);
        Assert.True(shell.Undo());
        Assert.False(shell.Nodes.Graph.Nodes.Single(n => n.InstanceId == "n_dither").Params.TryGetValue(param.Id, out ParamValue reverted)
            && MathF.Abs(reverted.X - (float)initialVal) > 1e-3f);
        Assert.False(shell.CanUndo);
    }
}
