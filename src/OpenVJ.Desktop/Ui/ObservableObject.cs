using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Minimal <see cref="INotifyPropertyChanged"/> base. The view models stay free of Avalonia types, so their logic
/// (filters, layout, formatting) is unit-testable without a UI thread or a control instance.
/// </summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
