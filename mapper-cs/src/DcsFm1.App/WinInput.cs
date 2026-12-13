using System.Diagnostics;
using System.Runtime.InteropServices;
using DcsFm1.Core.Macros;

namespace DcsFm1.App;

/// <summary>SendInput. Windows silently ignores it for programs running as administrator unless the Mapper is too.</summary>
public sealed class WinInput : IInputSender
{
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int Dx, Dy; public int Data; public uint Flags, Time; public IntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyInput { public ushort Vk, Scan; public uint Flags, Time; public IntPtr Extra; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] public MouseInput Mouse; [FieldOffset(0)] public KeyInput Key; }
    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public InputUnion U; }

    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint n, Input[] inputs, int size);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint type);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool LockWorkStation();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);

    private const uint KeyUp = 0x0002, Unicode = 0x0004, Extended = 0x0001;

    private static void Put(Input i)
    {
        if (SendInput(1, [i], Marshal.SizeOf<Input>()) != 1)
            throw new InvalidOperationException($"SendInput refused ({Marshal.GetLastWin32Error()})");
    }

    private static void Key(int vk, bool up)
    {
        bool ext = vk is >= 0x21 and <= 0x2E or 0x5B or 0x5C or 0xA3 or 0xA5 or >= 0xAD and <= 0xB3;
        Put(new Input { Type = 1, U = new InputUnion { Key = new KeyInput { Vk = (ushort)vk, Scan = (ushort)MapVirtualKey((uint)vk, 0), Flags = (up ? KeyUp : 0) | (ext ? Extended : 0) } } });
    }

    private static void Mouse(uint flags, int data = 0, int dx = 0, int dy = 0) =>
        Put(new Input { Type = 0, U = new InputUnion { Mouse = new MouseInput { Dx = dx, Dy = dy, Data = data, Flags = flags } } });

    private static int XButton(int code) => code switch { 3 => 1, 4 => 2, _ => 0 };

    /// <summary>The MASTER knob set the system volume (called on the macro thread).</summary>
    public Action<int>? VolumeSet;

    public void Send(Step s)
    {
        switch (s.Kind)
        {
            case StepKind.KeyDown: Key(s.Code, false); break;
            case StepKind.KeyUp: Key(s.Code, true); break;
            case StepKind.MouseDown: Mouse(s.Code switch { 1 => 0x0008u, 2 => 0x0020u, 3 or 4 => 0x0080u, _ => 0x0002u }, XButton(s.Code)); break;
            case StepKind.MouseUp: Mouse(s.Code switch { 1 => 0x0010u, 2 => 0x0040u, 3 or 4 => 0x0100u, _ => 0x0004u }, XButton(s.Code)); break;
            case StepKind.Open: Process.Start(new ProcessStartInfo(s.Text) { UseShellExecute = true })?.Dispose(); break;
            case StepKind.Wheel: Mouse(0x0800, s.Y * 120); break;
            case StepKind.HWheel: Mouse(0x1000, s.X * 120); break;
            case StepKind.Move: Mouse(0x0001, dx: s.X, dy: s.Y); break;
            case StepKind.MoveTo: SetCursorPos(s.X, s.Y); break;
            case StepKind.Lock: LockWorkStation(); break;          // Win+L cannot be typed by a program
            case StepKind.Brightness: MonitorBrightness.Change(s.X); break;
            case StepKind.Volume: SystemVolume.Set(s.X); VolumeSet?.Invoke(s.X); break;
            case StepKind.Text:
                foreach (char c in s.Text)
                    foreach (uint f in new[] { Unicode, Unicode | KeyUp })
                        Put(new Input { Type = 1, U = new InputUnion { Key = new KeyInput { Scan = c, Flags = f } } });
                break;
        }
    }

    /// <summary>Exe name of the window in front; null when it is this program (macros must not type into the Mapper).</summary>
    public static string? ForegroundApp()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out int pid);
        if (pid == Environment.ProcessId) return null;
        try { using var p = Process.GetProcessById(pid); return p.ProcessName; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return "?"; }
    }
}
