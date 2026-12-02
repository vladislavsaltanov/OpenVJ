using System.Globalization;
using System.Windows.Input;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// One pad of the bank grid (spec §12.3): the slot index, the bank title and whether the edit deck runs it.
/// <see cref="SelectCommand"/> is the only write this pad owns: it enqueues <c>SelectBank</c> through the owning
/// transport, so the engine still applies the switch at a frame boundary.
/// </summary>
public sealed class BankSlotViewModel : ObservableObject
{
    private bool _isActive;

    public BankSlotViewModel(int index, string title, ICommand selectCommand)
    {
        ArgumentNullException.ThrowIfNull(selectCommand);

        Index = index;
        Title = title ?? string.Empty;
        Caption = (index + 1).ToString(CultureInfo.InvariantCulture) + " " + Title;
        SelectCommand = selectCommand;
    }

    public int Index { get; }

    public string Title { get; }

    /// <summary>Pill label: the 1-based pad number (its own hotkey) then the bank title.</summary>
    public string Caption { get; }

    public ICommand SelectCommand { get; }

    /// <summary>
    /// [Query] True for the bank the pads last selected on the edit deck. Written by
    /// <see cref="TransportViewModel"/> only: a pad is a mirror of the transport's selection, not a second state.
    /// </summary>
    public bool IsActive
    {
        get => _isActive;
        internal set => SetProperty(ref _isActive, value);
    }
}
