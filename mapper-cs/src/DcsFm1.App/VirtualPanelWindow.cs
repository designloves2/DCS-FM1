using System.Windows;
using System.Windows.Media;
using DcsFm1.Core;

namespace DcsFm1.App;

/// <summary>Window around the virtual FM-1 panel.</summary>
public sealed class VirtualPanelWindow : Window
{
    public VirtualPanel Panel { get; }

    public VirtualPanelWindow(VirtualFm1 dev)
    {
        Title = "Virtual FM-1";
        DarkTitleBar.Apply(this);
        Width = 1000; Height = 640; MinWidth = 435; MinHeight = 270;
        Background = new SolidColorBrush(Color.FromRgb(0x0c, 0x0c, 0x0e));
        Panel = new VirtualPanel(dev);
        Content = Panel;
    }
}
