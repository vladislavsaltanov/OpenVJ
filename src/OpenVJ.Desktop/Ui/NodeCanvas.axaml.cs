using Avalonia.Controls;

namespace OpenVJ.Desktop.Ui;

/// <summary>DAG panel view: cables are drawn by <see cref="EdgeLayer"/>, cards by <see cref="NodeCard"/>.</summary>
public sealed partial class NodeCanvas : UserControl
{
    public NodeCanvas() => InitializeComponent();
}
