using System.IO;
﻿using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DcsFm1.Core;
using DcsFm1.Core.DcsBios;
using Microsoft.Win32;

namespace DcsFm1.App;

public partial class MainWindow : Window
{
    private static readonly string[] ActionNames = ["", "INC", "DEC", "TOGGLE", "SET", "PRESS", "RELEASE", "CYCLE"];
    private static readonly string[] Modes = ["always", "on_input", "on_change"];

    private readonly AppController _ctl;
    private readonly DispatcherTimer _ui;
    private string? _uid;
    private bool _building;
    private bool _hintShown;

    private readonly TextBlock _bios = new(), _devs = new(), _input = new() { Text = "Input: press Learn, then operate the FM-1" };
    private readonly ComboBox _devList = new() { Width = 340 };
    private readonly ListBox _ctlList = new();
    private readonly TextBox _alias = new(), _search = new(), _log = new() { IsReadOnly = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly ListView _table = new();
    private readonly TextBlock _ctlInfo = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly Dictionary<string, ComboBox> _act = [];
    private readonly ComboBox _step = new(), _mode = new();
    private readonly TextBox _setValue = new(), _label = new() { MaxLength = 16 }, _unit = new() { MaxLength = 4 }, _hold = new();
    private readonly CheckBox _invert = new() { Content = "invert direction / pot" }, _show = new() { Content = "show on FM-1 display" };

    public MainWindow(AppController ctl)
    {
        InitializeComponent();
        DarkTitleBar.Apply(this);
        // the implicit Window style does not reach this subclass: take the Python look explicitly
        Background = (Brush)FindResource("Win");
        Foreground = (Brush)FindResource("Fg");
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 12;
        _ctl = ctl;
        Content = BuildUi();
        FillControls();
        Closing += OnClosing;
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) Hide(); };     // minimize = to the tray
        _ui = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _ui.Tick += (_, _) => { if (IsVisible) RefreshStatus(); };
        _ui.Start();
        _ctl.MessageAdded += s => Dispatcher.BeginInvoke(() => { _log.AppendText(s + Environment.NewLine); _log.ScrollToEnd(); });
        IsVisibleChanged += (_, _) => { if (IsVisible) RefreshAll(); };
        RefreshAll();
    }

    // ---- window behaviour: closing and minimizing go to the tray --------------------------------------------------------------

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        var app = (App)Application.Current;
        if (app.Quitting) return;
        e.Cancel = true;
        Hide();
        if (!_hintShown)
        {
            _hintShown = true;
            app.Tray.Balloon("DCS-FM1 Mapper", "Still running in the tray. Right-click the icon to quit.");
        }
    }

    public void OpenFirmware(bool switchNow = false)
    {
        var window = new FirmwareWindow(_ctl) { Owner = IsVisible ? this : null };
        if (switchNow) window.ContentRendered += (_, _) => window.Switch();
        window.ShowDialog();
        RefreshAll();
    }

    // ---- layout -------------------------------------------------------------------------------------------------------------------------

    private static Button Btn(string text, RoutedEventHandler click)
    {
        var b = new Button { Content = text, Margin = new Thickness(4, 0, 0, 0), Padding = new Thickness(12, 4, 12, 4) };
        b.Click += click;
        return b;
    }

    private static void Row(Grid g, int row, string label, UIElement el)
    {
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var t = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 3, 8, 3) };
        Grid.SetRow(t, row); Grid.SetColumn(t, 0);
        Grid.SetRow(el, row); Grid.SetColumn(el, 1);
        if (el is FrameworkElement fe) fe.Margin = new Thickness(0, 2, 0, 2);
        g.Children.Add(t); g.Children.Add(el);
    }

    private UIElement BuildUi()
    {
        var root = new Grid { Margin = new Thickness(10) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(130) });

        // top bar
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var app = (App)Application.Current;
        var mode = Btn("", (_, _) => app.Macros.SetMode(!app.Macros.MacroMode));
        mode.FontWeight = FontWeights.Bold;
        buttons.Children.Add(mode);
        buttons.Children.Add(Btn("Scan FM-1", (_, _) => { _ctl.ScanPorts(); RefreshAll(); }));
        buttons.Children.Add(Btn("Virtual FM-1", (_, _) => ((App)Application.Current).OpenVirtualPanel()));
        buttons.Children.Add(Btn("⇄ 펌웨어 전환", (_, _) => OpenFirmware(switchNow: true)));
        buttons.Children.Add(Btn("Firmware...", (_, _) => OpenFirmware()));
        buttons.Children.Add(Btn("설정 불러오기", (_, _) => ImportSettings()));
        buttons.Children.Add(Btn("설정 저장", (_, _) => ExportSettings()));
        buttons.Children.Add(Btn("RUN", (_, _) => Run()));
        buttons.Children.Add(Btn("STOP", (_, _) => { _ctl.Stop(); RefreshStatus(); }));
        DockPanel.SetDock(buttons, Dock.Right);
        var status = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _bios.Margin = new Thickness(0, 0, 18, 0);
        status.Children.Add(_bios); status.Children.Add(_devs);
        // one FM-1 (now and then two): a small picker with its name is all the room the devices need
        var devices = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        devices.Children.Add(new TextBlock { Text = "FM-1", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        _alias.Width = 180; _alias.Margin = new Thickness(8, 0, 0, 0); _alias.ToolTip = "이름 (alias)";
        _alias.LostFocus += (_, _) => AliasChanged();
        _devList.SelectionChanged += (_, _) => DeviceChanged();
        devices.Children.Add(_devList); devices.Children.Add(_alias);
        DockPanel.SetDock(devices, Dock.Bottom);
        top.Children.Add(devices); top.Children.Add(buttons); top.Children.Add(status);
        Grid.SetRow(top, 0); root.Children.Add(top);

        // three columns
        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 400 });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(380) });
        Grid.SetRow(body, 1); root.Children.Add(body);

        var mid = new DockPanel { Margin = new Thickness(4, 0, 4, 0) };
        var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var bb = new StackPanel { Orientation = Orientation.Horizontal };
        bb.Children.Add(Btn("Learn", (_, _) => Learn()));
        bb.Children.Add(Btn("Assign selected control", (_, _) => Assign()));
        bb.Children.Add(Btn("Delete mapping", (_, _) => DeleteMapping()));
        DockPanel.SetDock(bb, Dock.Right);
        bar.Children.Add(bb); bar.Children.Add(_input);
        DockPanel.SetDock(bar, Dock.Top);
        mid.Children.Add(bar);
        mid.Children.Add(BuildEditor());
        _table.Height = 170;
        var gv = new GridView();
        foreach (var (h, w, path) in new[] { ("Input", 90, "Input"), ("Control", 170, "Control"), ("CW / Press", 90, "A1"), ("CCW / Release", 100, "A2"), ("Long", 70, "A3"), ("Display", 110, "Disp") })
            gv.Columns.Add(new GridViewColumn { Header = h, Width = w, DisplayMemberBinding = new System.Windows.Data.Binding(path) });
        _table.View = gv;
        _table.SelectionChanged += (_, _) => MappingSelected();
        DockPanel.SetDock(_table, Dock.Top);
        mid.Children.Add(_table);
        // the editor must fill the rest: re-add it last
        mid.Children.Remove(mid.Children[1]);
        mid.Children.Add(BuildEditorHost());
        Grid.SetColumn(mid, 2); body.Children.Add(mid);
        var s2 = new GridSplitter { Width = 6, HorizontalAlignment = HorizontalAlignment.Stretch };
        Grid.SetColumn(s2, 3); body.Children.Add(s2);

        var right = new DockPanel();
        _search.ToolTip = "Search F/A-18C controls (e.g. cont ctl ddi)";
        _search.TextChanged += (_, _) => FillControls();
        DockPanel.SetDock(_search, Dock.Top);
        _search.Margin = new Thickness(0, 0, 0, 4);
        DockPanel.SetDock(_ctlInfo, Dock.Bottom);
        right.Children.Add(_search); right.Children.Add(_ctlInfo); right.Children.Add(_ctlList);
        _ctlList.SelectionChanged += (_, _) => ControlSelected();
        _ctlList.MouseDoubleClick += (_, _) => Assign();
        Grid.SetColumn(right, 4); body.Children.Add(right);

        _log.Margin = new Thickness(0, 8, 0, 0);
        _log.FontFamily = new FontFamily("Consolas");
        Grid.SetRow(_log, 2); root.Children.Add(_log);

        // the DCS / Macro switch swaps the whole body (and the DCS-only buttons)
        var dcsParts = new UIElement[] { mid, s2, right };
        var dcsButtons = buttons.Children.OfType<Button>().Where(b => b.Content is "RUN" or "STOP").ToList();
        _macros = new MacroPanel(app.Macros);
        Grid.SetColumn(_macros, 2); Grid.SetColumnSpan(_macros, 3); body.Children.Add(_macros);
        void ShowMode()
        {
            bool macro = app.Macros.MacroMode;
            mode.Content = macro ? "모드: 매크로" : "모드: DCS";
            if (!macro && _macros.Visibility == Visibility.Visible) _macros.Leave();
            if (macro && _macros.Visibility != Visibility.Visible) _macros.Refresh();
            _macros.Visibility = macro ? Visibility.Visible : Visibility.Collapsed;
            foreach (var el in dcsParts.Concat(dcsButtons)) el.Visibility = macro ? Visibility.Collapsed : Visibility.Visible;
            _bios.Visibility = macro ? Visibility.Collapsed : Visibility.Visible;
        }
        _macros.Visibility = Visibility.Collapsed;
        ShowMode();
        app.Macros.ModeChanged += () => Dispatcher.BeginInvoke(ShowMode);
        return root;
    }

    private FrameworkElement _editorHost = null!;
    private MacroPanel _macros = null!;

    /// <summary>Keep macro edits when the app quits.</summary>
    public void SaveMacros()
    {
        if (_macros.Visibility == Visibility.Visible) _macros.Leave();
    }

    private UIElement BuildEditorHost() => _editorHost;

    private UIElement BuildEditor()
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        int r = 0;
        foreach (var (key, label) in new[] { ("clockwise", "clockwise"), ("counterclockwise", "counterclockwise"), ("press", "press"), ("release", "release"), ("long_press", "long press") })
        {
            var cb = new ComboBox { ItemsSource = ActionNames };
            cb.SelectionChanged += (_, _) => EditChanged();
            _act[key] = cb;
            Row(g, r++, label, cb);
        }
        _step.ItemsSource = Enumerable.Range(1, 16).ToList();
        _step.SelectionChanged += (_, _) => EditChanged();
        Row(g, r++, "step (xN)", _step);
        _setValue.TextChanged += (_, _) => EditChanged();
        Row(g, r++, "SET value", _setValue);
        _invert.Checked += (_, _) => EditChanged(); _invert.Unchecked += (_, _) => EditChanged();
        Row(g, r++, "", _invert);
        _show.Checked += (_, _) => EditChanged(); _show.Unchecked += (_, _) => EditChanged();
        Row(g, r++, "", _show);
        ScreenText.AsciiOnly(_label);
        _label.TextChanged += (_, _) => EditChanged();
        Row(g, r++, "label", _label);
        ScreenText.AsciiOnly(_unit);
        _unit.TextChanged += (_, _) => EditChanged();
        Row(g, r++, "unit", _unit);
        _mode.ItemsSource = Modes;
        _mode.SelectionChanged += (_, _) => EditChanged();
        Row(g, r++, "display mode", _mode);
        _hold.TextChanged += (_, _) => EditChanged();
        Row(g, r++, "hold (s)", _hold);
        var box = new GroupBox { Header = "Selected mapping", Content = new ScrollViewer { Content = g, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, Margin = new Thickness(0, 8, 0, 0) };
        _editorHost = box;
        return box;
    }

    // ---- refresh -----------------------------------------------------------------------------------------------------------------------

    private void RefreshAll()
    {
        RefreshStatus();
        RefreshDevices();
        RefreshTable();
        if (_ctl.PendingLearn is { } p && p.Uid == _uid) _input.Text = $"Input: {p.Type} {p.Id}  (choose a control, then Assign)";
    }

    private void RefreshStatus()
    {
        string st = _ctl.DcsBiosState();
        var col = st switch { "live" => "#3a8a2a", "error" => "#aa2222", _ => "#b85000" };
        _bios.Inlines.Clear();
        _bios.Inlines.Add("DCS-BIOS: ");
        _bios.Inlines.Add(new System.Windows.Documents.Run(st) { FontWeight = FontWeights.Bold, Foreground = (Brush)new BrushConverter().ConvertFromString(col)! });
        _bios.Inlines.Add($"  ({_ctl.Catalog.Controls.Count} controls)");
        int online = _ctl.Devices().Count(d => d.State == "online");
        _devs.Inlines.Clear();
        _devs.Inlines.Add("FM-1 online: ");
        _devs.Inlines.Add(new System.Windows.Documents.Run(online.ToString()) { FontWeight = FontWeights.Bold });
        _devs.Inlines.Add("   ");
        if (((App)Application.Current).Macros.MacroMode) _devs.Inlines.Add("매크로");
        else if (_ctl.Runtime.Engine.Running)
            _devs.Inlines.Add(new System.Windows.Documents.Run("RUNNING") { FontWeight = FontWeights.Bold, Foreground = (Brush)new BrushConverter().ConvertFromString("#3a8a2a")! });
        else _devs.Inlines.Add("stopped");
        if (_ctl.PendingLearn is { } p && p.Uid == _uid && _input.Text.StartsWith("Learning")) _input.Text = $"Input: {p.Type} {p.Id}  (choose a control, then Assign)";
        var rows = _ctl.Devices();
        if (_devList.Items.Count != rows.Count || rows.Select((r, i) => DevText(r) != (string)((ListBoxItem)_devList.Items[i]).Content).Any())
            RefreshDevices();
    }

    private static string DevText(DeviceRow r) => $"{r.Alias}  [{r.State}]  {r.Uid[..Math.Min(12, r.Uid.Length)]}";

    private void RefreshDevices()
    {
        _building = true;
        string? keep = _uid;
        _devList.Items.Clear();
        foreach (var r in _ctl.Devices())
        {
            var it = new ComboBoxItem { Content = DevText(r), Tag = r.Uid, Foreground = r.State == "online" ? Brushes.White : Brushes.Gray };
            _devList.Items.Add(it);
            if (r.Uid == keep) it.IsSelected = true;
        }
        _building = false;
        if (_uid is null && _devList.Items.Count > 0) _devList.SelectedIndex = 0;      // the only FM-1 is selected for you
    }

    private sealed record TableRow(string Id, string Input, string Control, string A1, string A2, string A3, string Disp);

    private static string ActText(ActionDef? a) => a is null ? "" : a.Action is "INC" or "DEC" ? $"{a.Action}x{a.Step}" : a.Action == "SET" ? $"SET {a.Value}" : a.Action;

    private void RefreshTable()
    {
        var dev = _uid is null ? null : _ctl.DeviceProfile(_uid);
        string? keep = (_table.SelectedItem as TableRow)?.Id;
        _building = true;
        _table.Items.Clear();
        foreach (var m in dev?.Mappings ?? [])
        {
            var row = new TableRow(m.MappingId, $"{m.InputType} {m.InputId}", m.ControlId, ActText(m.Clockwise ?? m.Press), ActText(m.Counterclockwise ?? m.Release),
                                   ActText(m.LongPress), m.Display.Enabled ? $"p{m.Display.Page} {m.Display.Mode}" : "off");
            _table.Items.Add(row);
            if (row.Id == keep) _table.SelectedItem = row;
        }
        _building = false;
        MappingSelected();
    }

    private void FillControls()
    {
        string q = _search.Text.Trim();
        var items = q.Length > 0 ? _ctl.Catalog.Search(q) : [.. _ctl.Catalog.Controls];
        _ctlList.Items.Clear();
        foreach (var c in items.OrderBy(c => c.Identifier, StringComparer.Ordinal).Take(600))
            _ctlList.Items.Add(new ListBoxItem { Content = $"{c.Identifier}   [{(c.HasInput ? "in" : "")}{(c.HasOutput ? "/out" : "")}]", Tag = c.Identifier });
    }

    // ---- selection ---------------------------------------------------------------------------------------------------------------------

    private void DeviceChanged()
    {
        if (_building) return;
        _uid = (_devList.SelectedItem as ListBoxItem)?.Tag as string;
        _alias.Text = _uid is null ? "" : _ctl.DeviceProfile(_uid)?.Alias ?? "";
        RefreshTable();
    }

    private void AliasChanged()
    {
        var d = _uid is null ? null : _ctl.DeviceProfile(_uid);
        if (d is not null && d.Alias != _alias.Text) { d.Alias = _alias.Text; RefreshDevices(); }
    }

    private Mapping? CurrentMapping()
    {
        if (_table.SelectedItem is not TableRow r || _uid is null) return null;
        return _ctl.DeviceProfile(_uid)?.Mappings.FirstOrDefault(m => m.MappingId == r.Id);
    }

    private void MappingSelected()
    {
        if (_building) return;
        var mp = CurrentMapping();
        _building = true;
        foreach (var (k, cb) in _act) cb.SelectedItem = mp?.Act(k)?.Action ?? "";
        var first = mp?.Clockwise ?? mp?.Press;
        _step.SelectedItem = first?.Step ?? 1;
        var sv = mp is null ? null : new[] { mp.Clockwise, mp.Counterclockwise, mp.Press, mp.Release, mp.LongPress }.FirstOrDefault(a => a?.Action == "SET");
        _setValue.Text = (sv?.Value ?? 0).ToString();
        _invert.IsChecked = mp?.Invert ?? false;
        _show.IsChecked = mp?.Display.Enabled ?? false;
        _label.Text = mp?.Display.Label ?? "";
        _unit.Text = mp?.Display.Unit ?? "";
        _mode.SelectedItem = mp?.Display.Mode ?? "always";
        _hold.Text = (mp?.Display.HoldS ?? 2.0).ToString(System.Globalization.CultureInfo.InvariantCulture);
        _building = false;
    }

    private void EditChanged()
    {
        if (_building) return;
        var mp = CurrentMapping();
        if (mp is null) return;
        int step = _step.SelectedItem is int s ? s : 1;
        int.TryParse(_setValue.Text, out int sv);
        ActionDef? Make(string key)
        {
            string name = _act[key].SelectedItem as string ?? "";
            if (name == "") return null;
            var old = mp.Act(key);
            return new ActionDef(name, step, name == "SET" ? sv : null) { Values = old?.Values ?? [] };
        }
        mp.Clockwise = Make("clockwise"); mp.Counterclockwise = Make("counterclockwise"); mp.Press = Make("press");
        mp.Release = Make("release"); mp.LongPress = Make("long_press");
        mp.Invert = _invert.IsChecked == true;
        mp.Display.Enabled = _show.IsChecked == true;
        mp.Display.Label = _label.Text; mp.Display.Unit = _unit.Text;
        mp.Display.Mode = _mode.SelectedItem as string ?? "always";
        if (double.TryParse(_hold.Text, System.Globalization.CultureInfo.InvariantCulture, out double hs) && hs > 0) mp.Display.HoldS = hs;
        string keepId = mp.MappingId;
        RefreshTable();
        _table.SelectedItem = _table.Items.OfType<TableRow>().FirstOrDefault(r => r.Id == keepId);
    }

    private void ControlSelected()
    {
        if (_ctlList.SelectedItem is not ListBoxItem it) { _ctlInfo.Text = ""; return; }
        var c = _ctl.Catalog.ById[(string)it.Tag];
        string ins = c.Inputs.Count > 0 ? string.Join(", ", c.Inputs.Select(i => i.Interface + (i.Argument is null ? "" : $"({i.Argument})"))) : "none (output only)";
        _ctlInfo.Text = $"{c.Identifier}\n{c.Description}\ncategory: {c.Category}\ninputs: {ins}\noutputs: {c.Outputs.Count}";
    }

    // ---- actions --------------------------------------------------------------------------------------------------------------------------

    private void Run()
    {
        var errs = _ctl.Run();
        if (errs.Count > 0) MessageBox.Show(this, string.Join("\n", errs.Take(20)), "RUN refused", MessageBoxButton.OK, MessageBoxImage.Warning);
        RefreshStatus();
    }

    private void Learn()
    {
        if (_uid is null) { MessageBox.Show(this, "Select a device first.", "Learn"); return; }
        _ctl.StartLearn(_uid);
        _input.Text = "Learning... operate a button or turn a knob on the FM-1";
    }

    private void Assign()
    {
        if (_ctlList.SelectedItem is not ListBoxItem it || _ctl.PendingLearn is not { } p || p.Uid != _uid)
        {
            MessageBox.Show(this, "Learn an input and select a control first.", "Assign");
            return;
        }
        var mp = _ctl.Assign(p.Uid, p.Type, p.Id, (string)it.Tag);
        _ctl.Note($"assigned {mp.InputType} {mp.InputId} -> {mp.ControlId}");
        RefreshTable();
    }

    private void DeleteMapping()
    {
        if (CurrentMapping() is { } mp && _uid is not null) { _ctl.DeleteMapping(_uid, mp.MappingId); RefreshTable(); }
    }

    private void ExportSettings()
    {
        var app = (App)Application.Current;
        if (app.Macros.MacroMode) _macros.Leave();                        // keep what is being typed
        var d = new SaveFileDialog { Filter = "DCS-FM1 설정 (*.json)|*.json", FileName = $"DCS-FM1-settings-{DateTime.Now:yyyyMMdd}.json" };
        if (d.ShowDialog(this) != true) return;
        try { SettingsBundle.Export(_ctl, app.Macros, d.FileName); _ctl.Note($"설정 저장: {d.FileName}"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, e.Message, "설정 저장 실패", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ImportSettings()
    {
        var app = (App)Application.Current;
        var d = new OpenFileDialog { Filter = "DCS-FM1 설정 (*.json)|*.json" };
        if (d.ShowDialog(this) != true) return;
        if (MessageBox.Show(this, "지금의 DCS 설정과 매크로를 이 파일의 내용으로 바꿉니다. 계속할까요?", "설정 불러오기",
                            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try
        {
            if (app.Macros.MacroMode) _macros.Leave();
            string keep = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DCS-FM1", "settings-before-import.json");
            Directory.CreateDirectory(Path.GetDirectoryName(keep)!);
            SettingsBundle.Export(_ctl, app.Macros, keep);                // a way back
            SettingsBundle.Import(_ctl, app.Macros, d.FileName);
            _ctl.Note($"설정 불러옴: {d.FileName} (이전 설정: {keep})");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or FormatException or InvalidOperationException)
        {
            MessageBox.Show(this, e.Message, "설정 불러오기 실패", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        if (app.Macros.MacroMode) _macros.Refresh();
        RefreshAll();
    }
}
