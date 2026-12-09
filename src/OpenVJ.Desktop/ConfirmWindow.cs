using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace OpenVJ.Desktop;

/// <summary>Answer of a <see cref="ConfirmWindow"/> prompt.</summary>
internal enum ConfirmChoice
{
    Primary,
    Secondary,
    Cancel,
}

/// <summary>
/// Minimal owned modal prompt (message + two or three buttons) for exit confirmation and autosave
/// restoration. Closing the window via X counts as <see cref="ConfirmChoice.Cancel"/>.
/// </summary>
internal sealed class ConfirmWindow : Window
{
    private readonly TaskCompletionSource<ConfirmChoice> _result = new();

    private ConfirmWindow(string message, string primary, string secondary, string? cancel)
    {
        Title = "OpenVJ";
        Width = 400;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        Background = new SolidColorBrush(Color.Parse("#101010"));
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        buttons.Children.Add(MakeButton(primary, ConfirmChoice.Primary));
        buttons.Children.Add(MakeButton(secondary, ConfirmChoice.Secondary));
        if (cancel is not null)
            buttons.Children.Add(MakeButton(cancel, ConfirmChoice.Cancel));

        Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 14,
            Children =
            {
                new TextBlock
                {
                    Text = message,
                    Foreground = new SolidColorBrush(Color.Parse("#E6E6E6")),
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                },
                buttons,
            },
        };

        Closed += (_, _) => _result.TrySetResult(ConfirmChoice.Cancel);
    }

    /// <summary>[Command] Shows the prompt over <paramref name="owner"/> and completes with the chosen answer.</summary>
    public static Task<ConfirmChoice> Show(Window owner, string message, string primary, string secondary, string? cancel = null)
    {
        ConfirmWindow window = new(message, primary, secondary, cancel);
        _ = window.ShowDialog(owner);
        return window._result.Task;
    }

    private Button MakeButton(string text, ConfirmChoice choice)
    {
        var button = new Button { Content = text, FontSize = 11, Padding = new Thickness(12, 5) };
        button.Click += (_, _) =>
        {
            _result.TrySetResult(choice);
            Close();
        };
        return button;
    }
}
