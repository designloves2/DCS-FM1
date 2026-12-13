using System.Drawing;
using System.Drawing.Drawing2D;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace DcsFm1.App;

public enum TrayState { Stopped, Running, Problem }

/// <summary>Start with Windows: a per-user Run entry that launches the Mapper straight into the tray.</summary>
public static class AutoStart
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "DCS-FM1 Mapper";

    private static string Command => $"\"{Environment.ProcessPath}\" --tray";

    public static bool IsEnabled()
    {
        using var k = Registry.CurrentUser.OpenSubKey(Key);
        return k?.GetValue(Name) is string s && s.Equals(Command, StringComparison.OrdinalIgnoreCase);
    }

    public static void Set(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(Key);
        if (on) k.SetValue(Name, Command);
        else k.DeleteValue(Name, throwOnMissingValue: false);
    }
}

/// <summary>The notification-area icon. A real NotifyIcon in a compiled app, living for the whole process.</summary>
public sealed class TrayHost : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private readonly WinForms.ToolStripMenuItem _run, _stop, _auto;
    private readonly Dictionary<TrayState, Icon> _icons = [];
    private TrayState _state = (TrayState)(-1);

    public event Action? OpenRequested, RunRequested, StopRequested, FirmwareRequested, QuitRequested;
    public event Action<bool>? MacroModeRequested;
    private readonly WinForms.ToolStripMenuItem _dcsMode, _macroMode;

    public void ShowMode(bool macro)
    {
        _dcsMode.Checked = !macro;
        _macroMode.Checked = macro;
    }

    public TrayHost()
    {
        foreach (TrayState s in Enum.GetValues<TrayState>()) _icons[s] = MakeIcon(s);
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Open Mapper", null, (_, _) => OpenRequested?.Invoke()).Font = new Font(menu.Font, FontStyle.Bold);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        _run = new WinForms.ToolStripMenuItem("RUN", null, (_, _) => RunRequested?.Invoke());
        _stop = new WinForms.ToolStripMenuItem("STOP", null, (_, _) => StopRequested?.Invoke());
        menu.Items.Add(_run);
        menu.Items.Add(_stop);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        _dcsMode = new WinForms.ToolStripMenuItem("DCS 모드", null, (_, _) => MacroModeRequested?.Invoke(false)) { Checked = true };
        _macroMode = new WinForms.ToolStripMenuItem("매크로 모드", null, (_, _) => MacroModeRequested?.Invoke(true));
        menu.Items.Add(_dcsMode);
        menu.Items.Add(_macroMode);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Firmware...", null, (_, _) => FirmwareRequested?.Invoke());
        menu.Items.Add("Show icon next to the clock...", null, (_, _) =>
        {   // Windows 11 keeps new tray icons in the hidden-icons overflow until the user switches them on here
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:taskbar") { UseShellExecute = true }); }
            catch (Exception) { /* settings page unavailable: nothing to do */ }
        });
        _auto = new WinForms.ToolStripMenuItem("Start with Windows") { CheckOnClick = true, Checked = AutoStart.IsEnabled() };
        _auto.CheckedChanged += (_, _) => { try { AutoStart.Set(_auto.Checked); } catch (Exception) { _auto.Checked = AutoStart.IsEnabled(); } };
        menu.Items.Add(_auto);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => QuitRequested?.Invoke());
        _icon = new WinForms.NotifyIcon { ContextMenuStrip = menu, Text = "DCS-FM1 Mapper", Visible = true };
        _icon.MouseClick += (_, e) => { if (e.Button == WinForms.MouseButtons.Left) OpenRequested?.Invoke(); };
        SetState(TrayState.Stopped, "DCS-FM1 Mapper: stopped");
    }

    public Icon CurrentIcon => _icons[_state];

    public void SetState(TrayState state, string tooltip)
    {
        if (state != _state)
        {
            _state = state;
            _icon.Icon = _icons[state];
            _run.Enabled = state != TrayState.Running;
            _stop.Enabled = state == TrayState.Running;
        }
        _icon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;           // NotifyIcon limit
    }

    public void Balloon(string title, string text) => _icon.ShowBalloonTip(4000, title, text, WinForms.ToolTipIcon.Info);

    /// <summary>Mint rounded square (the FM-1's colour) with a status dot: lime running, grey stopped, red problem.</summary>
    private static Icon MakeIcon(TrayState s)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var path = RoundedRect(new RectangleF(1, 3, 30, 26), 6);
            using (var b = new SolidBrush(Color.FromArgb(0x22, 0x22, 0x26))) g.FillPath(b, path);
            using (var b = new SolidBrush(Color.FromArgb(0x6F, 0xD6, 0xBD))) g.FillRectangle(b, 4, 16, 24, 10);
            using (var b = new SolidBrush(Color.FromArgb(0xA6, 0xEC, 0xDA)))
                for (int i = 0; i < 4; i++) g.FillRectangle(b, 5 + i * 6, 18, 4, 6);
            using (var b = new SolidBrush(Color.FromArgb(0x0C, 0x0C, 0x0E))) g.FillRectangle(b, 5, 6, 12, 8);
            var dot = s switch { TrayState.Running => Color.FromArgb(0xAA, 0xFF, 0x28), TrayState.Problem => Color.FromArgb(0xE8, 0x4C, 0x3C), _ => Color.Gray };
            using (var b = new SolidBrush(dot)) g.FillEllipse(b, 19, 5, 9, 9);
            using var pen = new Pen(Color.FromArgb(0x10, 0x10, 0x10), 1.2f);
            g.DrawEllipse(pen, 19, 5, 9, 9);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    private static GraphicsPath RoundedRect(RectangleF r, float d)
    {
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
