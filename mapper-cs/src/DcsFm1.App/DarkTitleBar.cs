using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DcsFm1.App;

/// <summary>Dark window caption (Windows 10 1809+/11), like the dark Qt window of the Python Mapper.</summary>
public static class DarkTitleBar
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void Apply(Window w) => w.SourceInitialized += (_, _) =>
    {
        int on = 1;
        var h = new WindowInteropHelper(w).Handle;
        if (DwmSetWindowAttribute(h, 20, ref on, sizeof(int)) != 0) DwmSetWindowAttribute(h, 19, ref on, sizeof(int));
    };
}
