using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace DcsFm1.App;

/// <summary>
/// The volume bar at the bottom centre of the screen while the MASTER knob turns.
/// It never takes the focus and lets clicks through, so the program in front is not disturbed.
/// </summary>
internal sealed class VolumeOsd : Window
{
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    private const double BarWidth = 280, BarHeight = 8;
    private readonly Border _fill;
    private readonly TextBlock _number;
    private readonly DispatcherTimer _hide;

    public VolumeOsd()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        SizeToContent = SizeToContent.WidthAndHeight;

        Brush Theme(string key) => (Brush)Application.Current.FindResource(key);
        _fill = new Border { Background = Theme("Accent"), CornerRadius = new CornerRadius(BarHeight / 2), HorizontalAlignment = HorizontalAlignment.Left };
        var track = new Border
        {
            Width = BarWidth, Height = BarHeight, Background = Theme("Line"), CornerRadius = new CornerRadius(BarHeight / 2),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 16, 0), Child = _fill,
        };
        _number = new TextBlock
        {
            Width = 48, FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = Theme("Fg"),
            TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock { Text = "볼륨", FontSize = 13, Foreground = Theme("Muted"), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(track);
        row.Children.Add(_number);
        Content = new Border
        {
            Background = Theme("Card"), BorderBrush = Theme("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14), Padding = new Thickness(20, 14, 20, 14), Child = row,
        };

        _hide = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
        _hide.Tick += (_, _) => { _hide.Stop(); Hide(); };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        // GWL_EXSTYLE; WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT (click-through)
        SetWindowLong(hwnd, -20, GetWindowLong(hwnd, -20) | 0x08000000 | 0x00000080 | 0x00000020);
    }

    public void ShowVolume(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        _fill.Width = BarWidth * percent / 100;
        _number.Text = percent.ToString();
        if (!IsVisible) Show();
        UpdateLayout();
        var area = SystemParameters.WorkArea;                     // main monitor, above the taskbar
        Left = area.Left + (area.Width - ActualWidth) / 2;
        Top = area.Bottom - ActualHeight - 48;
        _hide.Stop();
        _hide.Start();
    }
}
