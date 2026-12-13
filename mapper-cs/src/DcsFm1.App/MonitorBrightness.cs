using System.Runtime.InteropServices;

namespace DcsFm1.App;

/// <summary>
/// Screen brightness of external monitors over DDC/CI (brightness has no key code Windows accepts). Changes the
/// monitor under the mouse pointer. Monitors with DDC/CI switched off, and most laptop panels, do not answer.
/// </summary>
internal static class MonitorBrightness
{
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Physical { public IntPtr Handle; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Name; }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point p);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Point p, uint flags);
    [DllImport("dxva2.dll")] private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr monitor, out uint count);
    [DllImport("dxva2.dll", CharSet = CharSet.Unicode)] private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr monitor, uint count, [Out] Physical[] list);
    [DllImport("dxva2.dll")] private static extern bool DestroyPhysicalMonitors(uint count, Physical[] list);
    [DllImport("dxva2.dll")] private static extern bool GetMonitorBrightness(IntPtr monitor, out uint min, out uint current, out uint max);
    [DllImport("dxva2.dll")] private static extern bool SetMonitorBrightness(IntPtr monitor, uint value);

    public static void Change(int percent)
    {
        GetCursorPos(out var at);
        IntPtr screen = MonitorFromPoint(at, 2);
        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(screen, out uint count) || count == 0) throw Unsupported();
        var list = new Physical[count];
        if (!GetPhysicalMonitorsFromHMONITOR(screen, count, list)) throw Unsupported();
        try
        {
            if (!GetMonitorBrightness(list[0].Handle, out uint min, out uint now, out uint max)) throw Unsupported();
            int step = Math.Max(1, (int)(max - min) * Math.Abs(percent) / 100) * Math.Sign(percent);
            SetMonitorBrightness(list[0].Handle, (uint)Math.Clamp((int)now + step, (int)min, (int)max));
        }
        finally { DestroyPhysicalMonitors(count, list); }
    }

    private static InvalidOperationException Unsupported() =>
        new("this monitor does not accept brightness control (check DDC/CI in the monitor's own menu)");
}
