using System.Globalization;
using System.Windows.Input;
using OpenVJ.Control.Banks;
using OpenVJ.Control.Commands;
using OpenVJ.Control.Transport;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// The VJ drawer (spec §11.4, §12.3): deck choice, the A/B crossfader, the eight bank pads and the transport
/// readout.
/// <para>
/// [Command] Every control enqueues one <see cref="FrameCommand"/>; the render thread applies it at the frame
/// boundary, so a dragged fader costs one apply per frame and never touches the engine from the UI thread.
/// [Query] The readout mirrors <see cref="ITransportClock"/> through <see cref="Refresh"/>, which the window calls
/// from the 2 Hz metrics tick — the drawer owns no timer of its own.
/// </para>
/// </summary>
public sealed class TransportViewModel : ObservableObject
{
    private static readonly IReadOnlyList<BankSlotViewModel> NoBanks = Array.Empty<BankSlotViewModel>();

    private readonly Action<FrameCommand> _send;
    private IReadOnlyList<BankSlotViewModel> _banks = NoBanks;
    private ITransportClock? _clock;
    private int _selectedBank;
    private bool _isDeckA = true;
    private double _crossfader;
    private bool _isOpen;
    private string _bpmText = string.Empty;
    private string _beatText = string.Empty;
    private string _sourceText = string.Empty;

    // Last mirrored values: Refresh only reformats when the clock actually moved, so a 2 Hz tick costs no strings.
    private double _lastBpm = double.NaN;

    /// <summary>[Query] Current tempo for previews that follow Sync BPM.</summary>
    public double Bpm { get; private set; } = 120;
    private long _lastBar = -1;
    private int _lastBeatInBar = -1;
    private TransportSource _lastSource = (TransportSource)(-1);

    /// <param name="send">Producer end of the control queue, the same sink the shell gives the canvas.</param>
    public TransportViewModel(Action<FrameCommand> send)
    {
        _send = send ?? throw new ArgumentNullException(nameof(send));

        TapCommand = new RelayCommand(Tap);
        PreviousBankCommand = new RelayCommand(() => StepBank(-1));
        NextBankCommand = new RelayCommand(() => StepBank(1));
        DeckACommand = new RelayCommand(() => SelectDeck(Deck.A));
        DeckBCommand = new RelayCommand(() => SelectDeck(Deck.B));
        ToggleCommand = new RelayCommand(() => IsOpen = !IsOpen);
    }

    /// <summary>[Query] Bank pads in slot order; empty until <see cref="LoadBanks"/> has seen the session.</summary>
    public IReadOnlyList<BankSlotViewModel> Banks => _banks;

    /// <summary>[Query] Slot the pads and the <c>[</c> <c>]</c> keys step around.</summary>
    public int SelectedBank => _selectedBank;

    /// <summary>Raised when the edited bank changes, so the shell can reload that bank's modulation table.</summary>
    public event Action<int>? BankSelected;

    /// <summary>Raised when the edited deck changes between Deck A and Deck B.</summary>
    public event Action<Deck>? DeckSelected;

    /// <summary>[Command] One tempo tap; the clock averages the last eight intervals.</summary>
    public ICommand TapCommand { get; }

    public ICommand PreviousBankCommand { get; }

    public ICommand NextBankCommand { get; }

    public ICommand DeckACommand { get; }

    public ICommand DeckBCommand { get; }

    /// <summary>[Command] The <c>B</c> key and the bottom-bar chip: shows or hides the drawer.</summary>
    public ICommand ToggleCommand { get; }

    public bool IsDeckA => _isDeckA;

    public bool IsDeckB => !_isDeckA;

    /// <summary>[Query] True when the deck currently targeted by edits is parked asleep at the opposite crossfader extreme.</summary>
    public bool IsEditingSleepingDeck => _isDeckA ? _crossfader >= 1d : _crossfader <= 0d;

    /// <summary>[Query] Short badge warning when editing a deck that is currently off-air (sleeping).</summary>
    public string EditDeckSleepHint => IsEditingSleepingDeck
        ? $"Дека {(_isDeckA ? "A" : "B")} спит"
        : string.Empty;

    /// <summary>
    /// A/B blend position, clamped to 0..1; every accepted move is one <see cref="CommandKind.SetCrossfader"/>.
    /// A non-finite value (a slider still binding during load) is dropped instead of reaching the engine.
    /// </summary>
    public double Crossfader
    {
        get => _crossfader;
        set
        {
            double clamped = double.IsFinite(value) ? Math.Clamp(value, 0d, 1d) : _crossfader;
            if (!SetProperty(ref _crossfader, clamped))
                return;

            OnPropertyChanged(nameof(CrossfaderText));
            OnPropertyChanged(nameof(IsEditingSleepingDeck));
            OnPropertyChanged(nameof(EditDeckSleepHint));
            _send(new FrameCommand(CommandKind.SetCrossfader, 0, 0, (float)clamped, float.NaN));
        }
    }

    /// <summary>[Query] Which deck the fader lets through: a full-left or full-right position names one, else both.</summary>
    public string CrossfaderText => _crossfader <= 0d ? "A" : _crossfader >= 1d ? "B" : "A+B";

    public string BpmText
    {
        get => _bpmText;
        private set => SetProperty(ref _bpmText, value);
    }

    public string BeatText
    {
        get => _beatText;
        private set => SetProperty(ref _beatText, value);
    }

    public string SourceText
    {
        get => _sourceText;
        private set => SetProperty(ref _sourceText, value);
    }

    /// <summary>True when the drawer is on screen; the <c>B</c> key and the bottom-bar chip are the two writers.</summary>
    public bool IsOpen
    {
        get => _isOpen;
        private set
        {
            if (SetProperty(ref _isOpen, value))
                OnPropertyChanged(nameof(ToggleLabel));
        }
    }

    /// <summary>Chip caption: where it is while closed, what it does while open.</summary>
    public string ToggleLabel => _isOpen ? "B · скрыть панель" : "B · деки/банки";

    /// <summary>Always false: the autopilot sequence player is phase 2, so the drawer renders it disabled.</summary>
    public bool AutopilotEnabled => false;

    public string AutopilotText => "Автопилот";

    /// <summary>
    /// [Command] UI thread: binds the clock the readout mirrors. The viewport comes up after the shell, so the
    /// drawer is usable (and readable as empty) before this runs.
    /// </summary>
    public void Attach(ITransportClock clock)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        Refresh();
    }

    /// <summary>
    /// [Command] UI thread: mirrors the session's bank grid. The edit deck starts on slot 0 (the session loads the
    /// grid in slot order), so that slot is marked active until a pad or a key picks another one.
    /// </summary>
    public void LoadBanks(IReadOnlyList<SceneBank> banks, Deck editDeck)
    {
        ArgumentNullException.ThrowIfNull(banks);

        BankSlotViewModel[] slots = new BankSlotViewModel[banks.Count];
        for (int i = 0; i < banks.Count; i++)
        {
            int index = i; // capture per pad: the pad must enqueue its own slot, not the loop's last one
            slots[i] = new BankSlotViewModel(index, banks[i].Title, new RelayCommand(() => SelectSlot(index)));
        }

        _banks = slots;
        _selectedBank = Math.Clamp(_selectedBank, 0, Math.Max(0, slots.Length - 1));
        OnPropertyChanged(nameof(Banks));
        OnPropertyChanged(nameof(SelectedBank));
        SyncActive();

        _isDeckA = editDeck == Deck.A;
        OnPropertyChanged(nameof(IsDeckA));
        OnPropertyChanged(nameof(IsDeckB));
        OnPropertyChanged(nameof(IsEditingSleepingDeck));
        OnPropertyChanged(nameof(EditDeckSleepHint));
    }

    /// <summary>[Command] <c>Alt+1..8</c>: loads the bank at <paramref name="index"/> directly; a stray key is ignored.</summary>
    public void SetFlaggedBank(int index) => SelectSlot(index);

    /// <summary>
    /// [Command] Re-reads the clock and republishes the three readouts. Runs on the metrics tick: no LINQ, no
    /// allocations unless a value actually changed, and never throws while the clock is still missing.
    /// </summary>
    public void Refresh()
    {
        ITransportClock? clock = _clock;
        if (clock is null)
            return;

        double bpm = clock.Bpm;
        Bpm = bpm;
        if (bpm != _lastBpm)
        {
            _lastBpm = bpm;
            BpmText = bpm.ToString("F1", CultureInfo.InvariantCulture) + " BPM";
        }

        BeatState beat = clock.CurrentBeat;
        if (beat.Bar != _lastBar || beat.BeatInBar != _lastBeatInBar)
        {
            _lastBar = beat.Bar;
            _lastBeatInBar = beat.BeatInBar;
            // 1-based for the operator: the panel reads "такт 3 · доля 2", never "bar 0".
            BeatText = "такт " + (beat.Bar + 1).ToString(CultureInfo.InvariantCulture)
                + " · доля " + (beat.BeatInBar + 1).ToString(CultureInfo.InvariantCulture);
        }

        TransportSource source = clock.Source;
        if (source != _lastSource)
        {
            _lastSource = source;
            SourceText = source == TransportSource.Tap ? "Tap" : "Internal";
        }
    }

    // [Command] One tap is one queued command: the clock owns the averaging, the drawer only reports the tap.
    private void Tap() => _send(new FrameCommand(CommandKind.TapTempo, 0, 0, 0f, float.NaN));

    private void SelectSlot(int index)
    {
        if ((uint)index >= (uint)_banks.Count)
            return;

        _selectedBank = index;
        OnPropertyChanged(nameof(SelectedBank));
        SyncActive();
        _send(new FrameCommand(CommandKind.SelectBank, index, 0, 0f, float.NaN));
        BankSelected?.Invoke(index);
    }

    private void StepBank(int delta)
    {
        int count = _banks.Count;
        if (count == 0)
            return;

        int next = (_selectedBank + delta) % count;
        if (next < 0)
            next += count; // C# keeps the dividend's sign: `[` from slot 0 must land on the last slot, not on -1
        SelectSlot(next);
    }

    // [Command] The command goes out even for the deck already being edited: SelectDeck is idempotent in the engine.
    private void SelectDeck(Deck deck)
    {
        bool deckA = deck == Deck.A;
        _send(new FrameCommand(CommandKind.SelectDeck, deckA ? 0 : 1, 0, 0f, float.NaN));
        bool flipped = deckA != _isDeckA;
        if (flipped)
        {
            _isDeckA = deckA;
            OnPropertyChanged(nameof(IsDeckA));
            OnPropertyChanged(nameof(IsDeckB));
            OnPropertyChanged(nameof(IsEditingSleepingDeck));
            OnPropertyChanged(nameof(EditDeckSleepHint));
        }

        DeckSelected?.Invoke(deck);
    }

    // [Command] Pads mirror one index, so exactly one slot is active after any selection.
    private void SyncActive()
    {
        for (int i = 0; i < _banks.Count; i++)
            _banks[i].IsActive = i == _selectedBank;
    }
}
