using Avalonia.Controls;

namespace OpenVJ.Desktop.Ui;

/// <summary>Palette view: the controls only carry bindings, every decision lives in <see cref="EffectBrowserViewModel"/>.</summary>
public sealed partial class EffectBrowser : UserControl
{
    public EffectBrowser() => InitializeComponent();
}
