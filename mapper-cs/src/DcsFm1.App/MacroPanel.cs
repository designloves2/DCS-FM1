using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using DcsFm1.Core.Macros;

namespace DcsFm1.App;

/// <summary>Main-window panel shown in Macro mode (replaces the DCS panels): per-app bindings, FM-1 input picked by operating it ("Add by pressing FM-1").</summary>
public sealed class MacroPanel : UserControl
{
    private readonly MacroController _mac;
    private readonly ComboBox _apps = new() { MinWidth = 200 };
    private readonly ComboBox _running = new() { MinWidth = 180 };
    private readonly DataGrid _grid = new() { AutoGenerateColumns = false, CanUserAddRows = false, HeadersVisibility = DataGridHeadersVisibility.Column };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private ObservableCollection<MacroBinding> _rows = [];
    private AppMacros? _app;

    public MacroPanel(MacroController mac)
    {
        _mac = mac;
        var root = new DockPanel { Margin = new Thickness(6, 0, 0, 0) };
        var help = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8),
            Text = "동작 쓰는 법 (쉼표로 이어 쓰기):  ctrl+shift+s  ·  ctrl+c, wait 100, ctrl+v  ·  ctrl+click  ·  rclick  ·  dblclick  ·  " +
                   "scroll_up  ·  alt+scroll_down  ·  move 10 -5  ·  hold shift (누르는 동안 유지)  ·  text 안녕하세요",
        };
        DockPanel.SetDock(help, Dock.Top); root.Children.Add(help);

        var top = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        top.Children.Add(new TextBlock { Text = "앱", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        top.Children.Add(_apps);
        top.Children.Add(Btn("앱 삭제", RemoveApp));
        top.Children.Add(_running);
        top.Children.Add(Btn("실행 중인 앱 추가", AddApp));
        DockPanel.SetDock(top, Dock.Top); root.Children.Add(top);

        var bottom = new StackPanel();
        var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        row.Children.Add(Btn("FM-1을 눌러서 추가", LearnOne));
        row.Children.Add(Btn("선택 줄 삭제", DeleteRow));
        row.Children.Add(Btn("저장", () => { if (Commit()) _status.Text = "저장했습니다."; }));
        bottom.Children.Add(row);
        bottom.Children.Add(_status);
        DockPanel.SetDock(bottom, Dock.Bottom); root.Children.Add(bottom);

        _grid.Columns.Add(Column("입력", nameof(MacroBinding.Input), 140, readOnly: true));
        _grid.Columns.Add(Column("FM-1 화면 이름", nameof(MacroBinding.Label), 160));
        _grid.Columns.Add(Column("동작", nameof(MacroBinding.Action), 0));
        _grid.Background = (System.Windows.Media.Brush)FindResource("Base");
        _grid.RowBackground = _grid.Background;
        _grid.Foreground = (System.Windows.Media.Brush)FindResource("Fg");
        var header = new Style(typeof(System.Windows.Controls.Primitives.DataGridColumnHeader));
        header.Setters.Add(new Setter(BackgroundProperty, FindResource("Win")));
        header.Setters.Add(new Setter(ForegroundProperty, FindResource("Fg")));
        header.Setters.Add(new Setter(PaddingProperty, new Thickness(8, 4, 8, 4)));
        _grid.ColumnHeaderStyle = header;
        root.Children.Add(_grid);
        Content = root;

        _apps.SelectionChanged += (_, _) => ShowApp();
        _running.DropDownOpened += (_, _) => FillRunning();
        FillApps(_mac.Profile.Apps.FirstOrDefault()?.Process);
        _grid.CellEditEnding += (_, _) => Dispatcher.BeginInvoke(() => Commit());
    }

    /// <summary>Show what the profile holds now.</summary>
    public void Refresh()
    {
        string? current = _app?.Process;
        _app = null;                                  // do not write the old rows back over the profile
        FillApps(current);
    }

    /// <summary>Leaving Macro mode or quitting: stop learning and keep what was typed.</summary>
    public void Leave()
    {
        _mac.Learn(null);
        Commit();
    }

    private static Button Btn(string text, Action click)
    {
        var b = new Button { Content = text, Margin = new Thickness(6, 0, 6, 0), Padding = new Thickness(10, 3, 10, 3) };
        b.Click += (_, _) => click();
        return b;
    }

    private static DataGridTextColumn Column(string header, string path, double width, bool readOnly = false) => new()
    {
        Header = header, IsReadOnly = readOnly,
        Binding = new Binding(path) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
        Width = width > 0 ? new DataGridLength(width) : new DataGridLength(1, DataGridLengthUnitType.Star),
    };

    private void FillApps(string? select)
    {
        _apps.Items.Clear();
        foreach (var a in _mac.Profile.Apps) _apps.Items.Add(a.Process == "*" ? "* (그 밖의 모든 앱)" : a.Process);
        int i = _mac.Profile.Apps.FindIndex(a => a.Process == select);
        _apps.SelectedIndex = Math.Max(0, i);
    }

    private void FillRunning()
    {
        _running.Items.Clear();
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Process.GetProcesses())
            using (p)
                if (p.MainWindowHandle != IntPtr.Zero && p.Id != Environment.ProcessId) names.Add(p.ProcessName);
        foreach (var n in names) _running.Items.Add(n);
    }

    private void ShowApp()
    {
        Store();
        int i = _apps.SelectedIndex;
        _app = i >= 0 && i < _mac.Profile.Apps.Count ? _mac.Profile.Apps[i] : null;
        _rows = new ObservableCollection<MacroBinding>(_app?.Bindings ?? []);
        _grid.ItemsSource = _rows;
    }

    private void Store()
    {
        if (_app is not null) _app.Bindings = [.. _rows];
    }

    /// <summary>Write the edits to the profile and disk. Lines that cannot be understood are reported (and kept).</summary>
    private bool Commit()
    {
        _grid.CommitEdit(DataGridEditingUnit.Row, true);
        Store();
        _mac.Save();
        _mac.Paint(rebuild: true);
        foreach (var b in _rows.Where(b => b.Action.Trim().Length > 0))
            if (!MacroSyntax.TryParse(b.Action, out _, out var error)) { _status.Text = $"{b.Input}: {error}"; return false; }
        return true;
    }

    private void AddApp()
    {
        if (_running.SelectedItem is not string name) { _status.Text = "먼저 목록에서 실행 중인 앱을 고르세요."; return; }
        Commit();
        if (!_mac.Profile.Apps.Any(a => a.Process.Equals(name, StringComparison.OrdinalIgnoreCase)))
            _mac.Profile.Apps.Add(new AppMacros { Process = name });
        FillApps(name);
    }

    private void RemoveApp()
    {
        if (_app is null || _app.Process == "*") { _status.Text = "기본(*) 항목은 지울 수 없습니다."; return; }
        _mac.Profile.Apps.Remove(_app);
        _app = null;
        FillApps("*");
        _mac.Save();
    }

    private void LearnOne()
    {
        _status.Text = "FM-1의 버튼, 건반을 누르거나 노브를 돌리세요...";
        _mac.Learn(input => Dispatcher.BeginInvoke(() =>
        {
            var row = _rows.FirstOrDefault(r => r.Input == input);
            if (row is null) _rows.Add(row = new MacroBinding { Input = input });
            _grid.SelectedItem = row;
            _grid.ScrollIntoView(row);
            _status.Text = $"{input}: 화면 이름과 동작을 입력하세요.";
        }));
    }

    private void DeleteRow()
    {
        if (_grid.SelectedItem is MacroBinding b) { _rows.Remove(b); Commit(); }
    }
}
