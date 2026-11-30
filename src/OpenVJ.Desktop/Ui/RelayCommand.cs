using System.Windows.Input;

namespace OpenVJ.Desktop.Ui;

/// <summary>
/// Always-executable command: a button calls one method on its view model and nothing else. No can-execute state
/// exists in this slice, so <see cref="CanExecuteChanged"/> has no subscribers to notify.
/// </summary>
public sealed class RelayCommand : ICommand
{
    private readonly Action _execute;

    public RelayCommand(Action execute)
        => _execute = execute ?? throw new ArgumentNullException(nameof(execute));

    public event EventHandler? CanExecuteChanged
    {
        add { }
        remove { }
    }

    public bool CanExecute(object? parameter) => true;

    public void Execute(object? parameter) => _execute();
}

/// <summary>Command that carries a typed argument to its view model.</summary>
public sealed class RelayCommand<T> : ICommand
{
    private readonly Action<T> _execute;

    public RelayCommand(Action<T> execute)
        => _execute = execute ?? throw new ArgumentNullException(nameof(execute));

    public event EventHandler? CanExecuteChanged
    {
        add { }
        remove { }
    }

    public bool CanExecute(object? parameter) => true;

    public void Execute(object? parameter)
    {
        if (parameter is T value)
            _execute(value);
    }
}
