using System.Globalization;
using Microsoft.Extensions.Time.Testing;
using OpenVJ.Control.Banks;
using OpenVJ.Control.Commands;
using OpenVJ.Control.Modulation;
using OpenVJ.Control.Transport;
using OpenVJ.Core.Scene;
using OpenVJ.Desktop.Ui;
using Xunit;

namespace OpenVJ.Tests.Ui;

/// <summary>
/// Transport drawer logic (spec §11.4, §12.3): every control is one queued command, the pad grid mirrors the
/// session's bank order, and the readout is a mirror of the clock the metrics tick repaints. No Avalonia control is
/// instantiated.
/// </summary>
public sealed class TransportViewModelTests
{
    private static TransportViewModel Create(List<FrameCommand> sent) => new(command => sent.Add(command));

    private static IReadOnlyList<SceneBank> Grid(int count = 8)
    {
        SceneBank[] banks = new SceneBank[count];
        for (int i = 0; i < count; i++)
        {
            string number = (i + 1).ToString(CultureInfo.InvariantCulture);
            banks[i] = new SceneBank("bank_" + number, "Банк " + number, SceneGraph.Empty);
        }

        return banks;
    }

    [Fact]
    public void Tap_EnqueuesOneTapTempoCommand()
    {
        List<FrameCommand> sent = new();
        TransportViewModel transport = Create(sent);

        transport.TapCommand.Execute(null);

        FrameCommand command = Assert.Single(sent);
        Assert.Equal(CommandKind.TapTempo, command.Kind);
        Assert.True(float.IsNaN(command.Value2)); // no paired component travels with a tap
    }

    [Fact]
    public void Crossfader_ClampsToTheUnitIntervalAndSendsTheClampedValue()
    {
        List<FrameCommand> sent = new();
        TransportViewModel transport = Create(sent);
        Assert.Equal(0d, transport.Crossfader);

        transport.Crossfader = 1.7;
        Assert.Equal(1d, transport.Crossfader);
        Assert.Equal(CommandKind.SetCrossfader, sent[^1].Kind);
        Assert.Equal(1f, sent[^1].Value);

        transport.Crossfader = -0.4;
        Assert.Equal(0d, transport.Crossfader);
        Assert.Equal(0f, sent[^1].Value);

        transport.Crossfader = 0.5;
        Assert.Equal(0.5d, transport.Crossfader);
        Assert.Equal(0.5f, sent[^1].Value);
        Assert.Equal(3, sent.Count);
    }

    [Fact]
    public void CrossfaderText_NamesTheDecksTheFaderLetsThrough()
    {
        TransportViewModel transport = Create(new List<FrameCommand>());
        Assert.Equal("A", transport.CrossfaderText);

        transport.Crossfader = 0.5;
        Assert.Equal("A+B", transport.CrossfaderText);

        transport.Crossfader = 1;
        Assert.Equal("B", transport.CrossfaderText);
    }

    [Fact]
    public void LoadBanks_FillsOnePadPerSlotAndMarksTheEditDecksBank()
    {
        List<FrameCommand> sent = new();
        TransportViewModel transport = Create(sent);

        transport.LoadBanks(Grid(), Deck.A);

        Assert.Equal(8, transport.Banks.Count);
        Assert.Equal("Банк 1", transport.Banks[0].Title);
        Assert.Equal("1 Банк 1", transport.Banks[0].Caption);
        Assert.True(transport.Banks[0].IsActive);
        Assert.Equal(1, transport.Banks.Count(slot => slot.IsActive));
        Assert.Empty(sent); // listing the grid is not a command

        sent.Clear();
        transport.Banks[3].SelectCommand.Execute(null);

        Assert.Equal(3, transport.SelectedBank);
        Assert.True(transport.Banks[3].IsActive);
        Assert.False(transport.Banks[0].IsActive);
        Assert.Equal(1, transport.Banks.Count(slot => slot.IsActive));
        Assert.Equal(CommandKind.SelectBank, sent[0].Kind);
        Assert.Equal(3, sent[0].Slot);
    }

    [Fact]
    public void NextBankCommand_WrapsAroundAndEnqueuesTheNewSlot()
    {
        List<FrameCommand> sent = new();
        TransportViewModel transport = Create(sent);
        transport.LoadBanks(Grid(), Deck.A);

        transport.SetFlaggedBank(7);
        sent.Clear();

        transport.NextBankCommand.Execute(null);
        Assert.Equal(0, transport.SelectedBank);
        Assert.Equal(CommandKind.SelectBank, Assert.Single(sent).Kind);
        Assert.Equal(0, sent[^1].Slot);
        Assert.True(transport.Banks[0].IsActive);
        Assert.False(transport.Banks[7].IsActive);
    }

    [Fact]
    public void PreviousBankCommand_FromTheFirstSlotWrapsToTheLast()
    {
        List<FrameCommand> sent = new();
        TransportViewModel transport = Create(sent);
        transport.LoadBanks(Grid(), Deck.A);

        transport.PreviousBankCommand.Execute(null);

        Assert.Equal(7, transport.SelectedBank);
        Assert.Equal(7, sent[^1].Slot);
    }

    [Fact]
    public void BankCommands_OnAnEmptyGrid_DoNothing()
    {
        List<FrameCommand> sent = new();
        TransportViewModel transport = Create(sent);

        transport.NextBankCommand.Execute(null);
        transport.PreviousBankCommand.Execute(null);
        transport.SetFlaggedBank(3);

        Assert.Empty(sent);
        Assert.Equal(0, transport.SelectedBank);
    }

    [Fact]
    public void DeckButtons_EnqueueSelectDeckAndFlipTheActivePill()
    {
        List<FrameCommand> sent = new();
        TransportViewModel transport = Create(sent);
        Assert.True(transport.IsDeckA);
        Assert.False(transport.IsDeckB);

        transport.DeckBCommand.Execute(null);
        Assert.Equal(CommandKind.SelectDeck, sent[^1].Kind);
        Assert.Equal(1, sent[^1].Slot);
        Assert.True(transport.IsDeckB);
        Assert.False(transport.IsDeckA);

        transport.DeckACommand.Execute(null);
        Assert.Equal(0, sent[^1].Slot);
        Assert.True(transport.IsDeckA);
        Assert.False(transport.IsDeckB);
    }

    [Fact]
    public void LoadBanks_MirrorsTheEditDeckItWasGiven()
    {
        TransportViewModel transport = Create(new List<FrameCommand>());

        transport.LoadBanks(Grid(), Deck.B);

        Assert.True(transport.IsDeckB);
        Assert.False(transport.IsDeckA);
    }

    [Fact]
    public void Refresh_WithAClock_MirrorsBpmBeatAndSource()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time, bpm: 124.0);
        TransportViewModel transport = Create(new List<FrameCommand>());
        Assert.Equal(string.Empty, transport.BpmText); // nothing to mirror before Attach

        transport.Attach(clock);

        Assert.Equal("124.0 BPM", transport.BpmText);
        Assert.Equal("такт 1 · доля 1", transport.BeatText);
        Assert.Equal("Internal", transport.SourceText);

        time.Advance(TimeSpan.FromSeconds(2.0)); // 4.13 beats at 124 BPM: past the bar line, short of the next
        transport.Refresh();
        Assert.Equal("такт 2 · доля 1", transport.BeatText);
    }

    [Fact]
    public void Refresh_AfterTaps_ReportsTheTapGrid()
    {
        FakeTimeProvider time = new();
        using TransportClock clock = new(time);
        TransportViewModel transport = Create(new List<FrameCommand>());
        transport.Attach(clock);

        clock.Tap();
        time.Advance(TimeSpan.FromMilliseconds(480));
        clock.Tap();
        transport.Refresh();

        Assert.Equal("Tap", transport.SourceText);
        Assert.Equal("125.0 BPM", transport.BpmText); // 60 / 0.48 s
    }

    [Fact]
    public void Refresh_WithoutAClock_LeavesTheReadoutsEmptyAndDoesNotThrow()
    {
        TransportViewModel transport = Create(new List<FrameCommand>());

        transport.Refresh();
        transport.Refresh();

        Assert.Equal(string.Empty, transport.BpmText);
        Assert.Equal(string.Empty, transport.BeatText);
        Assert.Equal(string.Empty, transport.SourceText);
    }

    [Fact]
    public void ToggleCommand_OpensTheDrawerAndRetitlesTheChip()
    {
        TransportViewModel transport = Create(new List<FrameCommand>());
        Assert.False(transport.IsOpen);
        Assert.Equal("B · деки/банки", transport.ToggleLabel);
        Assert.False(transport.AutopilotEnabled); // phase 2: the control renders disabled

        transport.ToggleCommand.Execute(null);
        Assert.True(transport.IsOpen);
        Assert.Equal("B · скрыть панель", transport.ToggleLabel);

        transport.ToggleCommand.Execute(null);
        Assert.False(transport.IsOpen);
    }

    [Fact]
    public void IsEditingSleepingDeck_TracksCrossfaderAndDeckSelection_AndRaisesDeckSelected()
    {
        TransportViewModel transport = Create(new List<FrameCommand>());
        Deck? raised = null;
        transport.DeckSelected += d => raised = d;

        Assert.False(transport.IsEditingSleepingDeck);

        transport.DeckBCommand.Execute(null);
        Assert.Equal(Deck.B, raised);
        Assert.True(transport.IsEditingSleepingDeck);
        Assert.NotEmpty(transport.EditDeckSleepHint);

        transport.Crossfader = 0.5;
        Assert.False(transport.IsEditingSleepingDeck);

        transport.Crossfader = 1.0;
        Assert.False(transport.IsEditingSleepingDeck);

        transport.DeckACommand.Execute(null);
        Assert.Equal(Deck.A, raised);
        Assert.True(transport.IsEditingSleepingDeck);
    }
}
