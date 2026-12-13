using System.Diagnostics;
using System.Runtime.InteropServices;
using DcsFm1.Core.Macros;

namespace DcsFm1.App;

/// <summary>
/// Low-level keyboard and mouse hooks, installed only while the user is scanning a key or recording a macro.
/// Nothing is stored or sent anywhere: events go straight into the <see cref="MacroRecorder"/> of the macro
/// being edited. Events typed by programs (including our own macros) are ignored.
/// </summary>
public sealed class InputHook : IDisposable
{
    private delegate IntPtr Proc(int code, IntPtr w, IntPtr l);
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyData { public int Vk, Scan, Flags, Time; public IntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseData { public Point At; public int Data, Flags, Time; public IntPtr Extra; }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, Proc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);

    private readonly MacroRecorder _rec;
    private readonly bool _scanOneKey;
    private readonly Proc _keys, _mouse;                 // kept alive while hooked
    private IntPtr _kh, _mh;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    /// <summary>Raised after each recorded step; in scan mode the first one ends the scan.</summary>
    public event Action? Changed;

    /// <param name="scanOneKey">Scan mode: take the next key or mouse combination (it does not reach Windows).
    /// A plain left click is left alone so the Mapper stays usable.</param>
    public InputHook(MacroRecorder rec, bool scanOneKey)
    {
        _rec = rec;
        _scanOneKey = scanOneKey;
        _keys = OnKey;
        _mouse = OnMouse;
        IntPtr mod = GetModuleHandle(null);
        _kh = SetWindowsHookEx(13, _keys, mod, 0);
        _mh = SetWindowsHookEx(14, _mouse, mod, 0);
    }

    private static bool Ours(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out int pid);
        return pid == Environment.ProcessId;
    }

    private IntPtr OnKey(int code, IntPtr w, IntPtr l)
    {
        if (code >= 0 && _kh != IntPtr.Zero)
        {
            var k = Marshal.PtrToStructure<KeyData>(l);
            bool injected = (k.Flags & 0x10) != 0;
            // recording skips keys typed into the Mapper itself; a scan is asked for from the Mapper
            if (!injected && (_scanOneKey || !Ours(GetForegroundWindow())))
            {
                int before = _rec.Count;
                _rec.Key(k.Vk, w == 0x100 || w == 0x104, _clock.ElapsedMilliseconds);
                if (_rec.Count != before) Changed?.Invoke();
                if (_scanOneKey) return 1;               // swallow: Ctrl+S or the Win key must not act now
            }
        }
        return CallNextHookEx(_kh, code, w, l);
    }

    private IntPtr OnMouse(int code, IntPtr w, IntPtr l)
    {
        if (code >= 0 && _mh != IntPtr.Zero)
        {
            int msg = (int)w;
            if (msg is 0x201 or 0x204 or 0x207 or 0x20B or 0x20A or 0x20E)   // button downs, wheel, tilt
            {
                var m = Marshal.PtrToStructure<MouseData>(l);
                int high = (short)(m.Data >> 16);
                bool plainLeft = msg == 0x201 && !_rec.ModifierHeld;
                if ((m.Flags & 1) == 0 && (_scanOneKey ? !plainLeft : !Ours(WindowFromPoint(m.At))))
                {
                    long ms = _clock.ElapsedMilliseconds;
                    if (msg == 0x20A) _rec.Wheel(high > 0, ms);
                    else if (msg == 0x20E) _rec.Tilt(high > 0, ms);
                    else _rec.Click(msg switch { 0x204 => 1, 0x207 => 2, 0x20B => high == 2 ? 4 : 3, _ => 0 }, m.At.X, m.At.Y, ms);
                    Changed?.Invoke();
                    if (_scanOneKey) return 1;
                }
            }
        }
        return CallNextHookEx(_mh, code, w, l);
    }

    public void Dispose()
    {
        if (_kh != IntPtr.Zero) UnhookWindowsHookEx(_kh);
        if (_mh != IntPtr.Zero) UnhookWindowsHookEx(_mh);
        _kh = _mh = IntPtr.Zero;
    }
}
