using System.IO;
using System.Windows;
using System.Windows.Controls;
using DcsFm1.Core;
using DcsFm1.Core.Flash;
using Microsoft.Win32;

namespace DcsFm1.App;

/// <summary>
/// Firmware window: back up the installed firmware, install the DCS firmware, restore a backup, restore M-VAVE's
/// stock firmware. All USB work is M-Flasher's; the rules are <see cref="FirmwareManager"/>'s.
/// </summary>
public sealed class FirmwareWindow : Window
{
    private readonly AppController _ctl;
    private readonly Settings _st;
    private readonly TextBox _exe = new(), _dcs = new(), _stock = new(), _dir = new();
    private readonly TextBlock _unit = new() { Text = "Unit: not checked", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 4) };
    private readonly ProgressBar _bar = new() { Height = 6, Margin = new Thickness(0, 6, 0, 6), Minimum = 0, Maximum = 1 };
    private readonly TextBox _log = new() { IsReadOnly = true, FontFamily = new System.Windows.Media.FontFamily("Consolas"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.Wrap };
    private readonly List<Button> _buttons = [];
    private readonly ListBox _backups = new() { Height = 130, Margin = new Thickness(0, 2, 0, 6) };
    private bool _busy;

    private sealed record Entry(BackupRecord Record)
    {
        public override string ToString() =>
            $"{(Record.Saved.Length > 0 ? Record.Saved : File.GetLastWriteTime(Record.BinPath).ToString("yyyy-MM-dd HH:mm"))}   " +
            $"{(Record.Firmware.Length > 0 ? Record.Firmware : "알 수 없는 펌웨어")}   기기 {Record.UnitId}   [{Path.GetFileName(Path.GetDirectoryName(Record.BinPath))}]";
    }

    /// <summary>Every verified backup under the backup folder, newest first (no USB access).</summary>
    private void ListBackups()
    {
        string dir = _dir.Text.Trim();
        _backups.Items.Clear();
        try
        {
            foreach (var r in new FirmwareManager(new MFlasher(new ProcessRunner(""), _ => { }), dir).Backups().AsEnumerable().Reverse())
                _backups.Items.Add(new Entry(r));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { Append("백업 폴더를 읽지 못했습니다: " + e.Message); }
    }

    public FirmwareWindow(AppController ctl)
    {
        _ctl = ctl;
        _st = Settings.Load();
        Title = "Firmware";
        Width = 800; Height = 640; MinWidth = 640; MinHeight = 480;
        Background = (System.Windows.Media.Brush)FindResource("Win");
        Foreground = (System.Windows.Media.Brush)FindResource("Fg");
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI");
        FontSize = 12;
        DarkTitleBar.Apply(this);
        _bar.Background = (System.Windows.Media.Brush)FindResource("Base");
        _bar.Foreground = (System.Windows.Media.Brush)FindResource("Accent");
        _bar.BorderThickness = new Thickness(0);
        Content = Build();
        _dir.TextChanged += (_, _) => ListBackups();
        ListBackups();
        // the Mapper must not hold the unit's MIDI ports while M-Flasher works
        _ctl.Stop();
        _ctl.ReleasePorts();
        Append("The Mapper stopped and released the FM-1's MIDI ports.");
        Closing += (_, e) => { if (_busy) e.Cancel = true; else _ctl.ScanPorts(); };
    }

    private UIElement Build()
    {
        var root = new DockPanel { Margin = new Thickness(12) };
        var note = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10),
            Text = "Back up first. The FM-1 may already run custom firmware (SLOOP, ...): the backup saves whatever is on it, so you can " +
                   "always go back. Nothing is written without a verified backup of what is on the unit now.",
        };
        DockPanel.SetDock(note, Dock.Top); root.Children.Add(note);

        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        string exeGuess = _st.MFlasherExe.Length > 0 ? _st.MFlasherExe : MFlasher.FindExe() ?? "";
        PathRow(g, 0, "M-Flasher", _exe, exeGuess, () => PickFile(_exe, "Programs (*.exe)|*.exe|All|*.*"));
        PathRow(g, 1, "DCS firmware", _dcs, _st.DcsPackage, () => PickFile(_dcs, "Packages (*.fwsc)|*.fwsc|All|*.*"));
        PathRow(g, 2, "M-VAVE stock firmware", _stock, _st.StockPackage, () => PickFile(_stock, "Packages (*.fwsc)|*.fwsc|All|*.*"));
        PathRow(g, 3, "Backup folder", _dir, _st.BackupDir, PickDir);
        DockPanel.SetDock(g, Dock.Top); root.Children.Add(g);
        DockPanel.SetDock(_unit, Dock.Top); root.Children.Add(_unit);

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (text, fn) in new (string, Action)[]
                 { ("기기 확인", Detect), ("지금 상태 백업", Backup), ("DCS 펌웨어 설치", Install),
                   ("선택한 백업 복원", Restore), ("M-VAVE 순정 복원", Stock) })
        {
            var b = new Button { Content = text, Margin = new Thickness(0, 0, 6, 0) };
            b.Click += (_, _) => fn();
            _buttons.Add(b);
            row.Children.Add(b);
        }
        var swap = new Button { Content = "⇄  펌웨어 전환 (DCS ↔ 이전)", FontSize = 16, FontWeight = FontWeights.Bold, Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(0, 0, 0, 8) };
        swap.Click += (_, _) => Switch();
        _buttons.Add(swap);
        DockPanel.SetDock(swap, Dock.Top); root.Children.Add(swap);
        DockPanel.SetDock(row, Dock.Top); root.Children.Add(row);
        DockPanel.SetDock(_bar, Dock.Top); root.Children.Add(_bar);
        var list = new DockPanel();
        var head = new TextBlock { Text = "저장된 백업 (최신 순): 하나를 고르고 「선택한 백업 복원」", Margin = new Thickness(0, 0, 0, 2) };
        DockPanel.SetDock(head, Dock.Top); list.Children.Add(head);
        list.Children.Add(_backups);
        DockPanel.SetDock(list, Dock.Top); root.Children.Add(list);
        root.Children.Add(_log);
        return root;
    }

    private static void PathRow(Grid g, int r, string label, TextBox box, string value, Action pick)
    {
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        box.Text = value; box.Margin = new Thickness(0, 3, 6, 3);
        var l = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        var b = new Button { Content = "Browse", Margin = new Thickness(0, 3, 0, 3) };
        b.Click += (_, _) => pick();
        Grid.SetRow(l, r); Grid.SetRow(box, r); Grid.SetRow(b, r);
        Grid.SetColumn(box, 1); Grid.SetColumn(b, 2);
        g.Children.Add(l); g.Children.Add(box); g.Children.Add(b);
    }

    private void PickFile(TextBox box, string filter)
    {
        var d = new OpenFileDialog { Filter = filter, InitialDirectory = Directory.Exists(Path.GetDirectoryName(box.Text)) ? Path.GetDirectoryName(box.Text) : null };
        if (d.ShowDialog(this) == true) box.Text = d.FileName;
    }

    private void PickDir()
    {
        var d = new OpenFolderDialog { InitialDirectory = Directory.Exists(_dir.Text) ? _dir.Text : null };
        if (d.ShowDialog(this) == true) _dir.Text = d.FolderName;
    }

    // ---- plumbing -------------------------------------------------------------------------------------------------------------

    private void Append(string s) { _log.AppendText(s + Environment.NewLine); _log.ScrollToEnd(); }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        foreach (var b in _buttons) b.IsEnabled = !busy;
        _bar.IsIndeterminate = busy;
    }

    private bool Confirm(string msg) =>
        Dispatcher.Invoke(() => MessageBox.Show(this, msg, "Confirm", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes);

    private void Run(Action<FirmwareManager> task)
    {
        if (_busy) return;
        _st.MFlasherExe = _exe.Text.Trim(); _st.DcsPackage = _dcs.Text.Trim();
        _st.StockPackage = _stock.Text.Trim(); _st.BackupDir = _dir.Text.Trim();
        try { _st.Save(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* not critical */ }
        string? exe = _st.MFlasherExe.Length > 0 ? _st.MFlasherExe : MFlasher.FindExe();
        if (exe is null || !File.Exists(exe))
        {
            MessageBox.Show(this, "M-Flasher not found. Build or download it (github.com/jvitkauskas/m-flasher) and set its path.", "Firmware");
            return;
        }
        void Log(string s) => Dispatcher.BeginInvoke(() => Append(s));
        var mgr = new FirmwareManager(new MFlasher(new ProcessRunner(exe), Log), _st.BackupDir, Log, Confirm);
        SetBusy(true);
        Task.Run(() =>
        {
            string? err = null;
            try { task(mgr); }
            catch (Exception e) when (e is FirmwareException or MFlasherException or IOException) { err = e.Message; }
            catch (Exception e) { err = $"unexpected error: {e.GetType().Name}: {e.Message}"; }   // never leave the window stuck on "busy"
            Dispatcher.BeginInvoke(() =>
            {
                SetBusy(false);
                ListBackups();
                if (err is null) Append("Done.");
                else { Append("ERROR: " + err); MessageBox.Show(this, err, "Firmware", MessageBoxButton.OK, MessageBoxImage.Warning); }
            });
        });
    }

    // ---- actions ---------------------------------------------------------------------------------------------------------------

    private void Detect() => Run(m =>
    {
        var i = m.Inspect();
        int n = i.UnitId is null ? 0 : m.Backups(i.UnitId).Count;
        Dispatcher.BeginInvoke(() =>
        {
            Append($"Unit {i.UnitId ?? "unknown"}: {i.Model}, firmware {i.Firmware}, flash {i.FlashId}");
            Append($"{n} verified backup(s) of this unit in {m.BackupDir}");
            _unit.Text = $"Unit {i.UnitId ?? "unknown"} - runs {(i.Firmware.Length > 0 ? i.Firmware : "unknown")} - {n} backup(s)";
        });
    });

    public void Switch() { string p = _dcs.Text.Trim(); Run(m => m.Switch(p)); }
    private void Backup() => Run(m => m.BackupCurrent());
    private void Install() { string p = _dcs.Text.Trim(); Run(m => m.InstallDcs(p)); }
    private void Stock() { string p = _stock.Text.Trim(); Run(m => m.RestoreStock(p)); }

    private void Restore()
    {
        if (_backups.SelectedItem is not Entry entry) { Append("위 목록에서 복원할 백업을 먼저 고르세요."); return; }
        string path = entry.Record.BinPath;
        Run(m => m.RestoreBackup(path));
    }
}
