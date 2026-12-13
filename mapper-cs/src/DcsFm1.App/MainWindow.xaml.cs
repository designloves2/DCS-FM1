using System.IO;
using System.ComponentModel;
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
    private readonly CheckBox _invert = new() { Content = "방향 반대로" }, _show = new() { Content = "FM-1 화면에 표시" };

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

    private Action _showMode = () => { };

    public void ShowDcsBiosGuide()
    {
        new DcsBiosGuide(() =>
        {
            if (!_ctl.ReloadCatalog()) return false;
            FillControls();
            _showMode();
            ((App)Application.Current).Macros.SetMode(false);
            RefreshAll();
            return true;
        }) { Owner = this }.ShowDialog();
    }

    private Brush Res(string key) => (Brush)FindResource(key);

    private Border CardBox(UIElement child) =>
        new() { Background = Res("Card"), CornerRadius = new CornerRadius(14), Padding = new Thickness(16), Child = child };

    private Button Nav(string text, Action click)
    {
        var b = new Button { Content = text, Style = (Style)FindResource("Nav"), Margin = new Thickness(0, 0, 0, 2) };
        b.Click += (_, _) => click();
        return b;
    }

    private TextBlock Heading(string text) => new() { Text = text, Foreground = Res("Muted"), FontSize = 11, Margin = new Thickness(12, 18, 0, 6) };

    private UIElement BuildUi()
    {
        var app = (App)Application.Current;
        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(212) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // ---- sidebar: mode, the FM-1, tools
        var side = new StackPanel { Margin = new Thickness(12, 16, 12, 12) };
        side.Children.Add(new TextBlock { Text = "DCS-FM1", FontSize = 20, FontWeight = FontWeights.Bold, Margin = new Thickness(12, 0, 0, 0) });
        side.Children.Add(Heading("모드"));
        var dcsMode = Nav("✈  DCS World", () => { if (_ctl.HasDcsBios) app.Macros.SetMode(false); else ShowDcsBiosGuide(); });
        var macroMode = Nav("⌨  매크로", () => app.Macros.SetMode(true));
        side.Children.Add(dcsMode); side.Children.Add(macroMode);

        side.Children.Add(Heading("FM-1"));
        _devs.Margin = new Thickness(12, 0, 0, 8);
        side.Children.Add(_devs);
        _devList.Width = double.NaN; _devList.Margin = new Thickness(0, 0, 0, 6);
        _devList.SelectionChanged += (_, _) => DeviceChanged();
        side.Children.Add(_devList);
        _alias.ToolTip = "이름 (alias)";
        _alias.LostFocus += (_, _) => AliasChanged();
        side.Children.Add(_alias);

        side.Children.Add(Heading("펌웨어"));
        side.Children.Add(Nav("⇄  펌웨어 전환", () => OpenFirmware(switchNow: true)));
        side.Children.Add(Nav("⚙  백업·복원", () => OpenFirmware()));
        side.Children.Add(Heading("설정"));
        side.Children.Add(Nav("⤓  저장", ExportSettings));
        side.Children.Add(Nav("⤒  불러오기", ImportSettings));
        side.Children.Add(Heading("도구"));
        side.Children.Add(Nav("↻  FM-1 다시 찾기", () => { _ctl.ScanPorts(); RefreshAll(); }));
        side.Children.Add(Nav("▣  가상 FM-1", () => app.OpenVirtualPanel()));
        side.Children.Add(Nav("≡  기록 보기", () => _log.Visibility = _log.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible));
        var sideBox = new Border { Background = Res("Side"), Child = new ScrollViewer { Content = side, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
        root.Children.Add(sideBox);

        // ---- main: header, page, log
        var main = new DockPanel { Margin = new Thickness(20, 16, 20, 16) };
        Grid.SetColumn(main, 1); root.Children.Add(main);

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
        var run = new Button { Content = "▶  RUN", Style = (Style)FindResource("Primary"), Padding = new Thickness(22, 8, 22, 8), Margin = new Thickness(8, 0, 0, 0) };
        run.Click += (_, _) => Run();
        var stop = new Button { Content = "■  STOP", Padding = new Thickness(18, 8, 18, 8), Margin = new Thickness(8, 0, 0, 0) };
        stop.Click += (_, _) => { _ctl.Stop(); RefreshStatus(); };
        DockPanel.SetDock(stop, Dock.Right); header.Children.Add(stop);
        DockPanel.SetDock(run, Dock.Right); header.Children.Add(run);
        _bios.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(_bios, Dock.Right); header.Children.Add(_bios);
        var titles = new StackPanel();
        var title = new TextBlock { FontSize = 24, FontWeight = FontWeights.Bold };
        var sub = new TextBlock { Foreground = Res("Muted") };
        titles.Children.Add(title); titles.Children.Add(sub);
        header.Children.Add(titles);
        DockPanel.SetDock(header, Dock.Top); main.Children.Add(header);

        _log.Height = 120; _log.Margin = new Thickness(0, 12, 0, 0); _log.FontFamily = new FontFamily("Consolas");
        _log.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(_log, Dock.Bottom); main.Children.Add(_log);

        var pages = new Grid();
        main.Children.Add(pages);

        // ---- DCS page: mappings on the left, the aircraft's controls on the right
        var dcs = new Grid();
        dcs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 380 });
        dcs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        dcs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(340) });

        var mid = new DockPanel();
        _input.Text = "「입력 배우기」를 누르고 FM-1을 조작하세요";
        _input.Foreground = Res("Accent"); _input.Margin = new Thickness(0, 10, 0, 10); _input.TextWrapping = TextWrapping.Wrap;
        var learn = new Button { Content = "① 입력 배우기", Style = (Style)FindResource("Primary") };
        learn.Click += (_, _) => Learn();
        var assign = new Button { Content = "② 선택한 컨트롤 지정", Margin = new Thickness(8, 0, 0, 0) };
        assign.Click += (_, _) => Assign();
        var remove = new Button { Content = "매핑 삭제", Margin = new Thickness(8, 0, 0, 0) };
        remove.Click += (_, _) => DeleteMapping();
        var bar = new StackPanel { Orientation = Orientation.Horizontal };
        bar.Children.Add(learn); bar.Children.Add(assign); bar.Children.Add(remove);
        DockPanel.SetDock(bar, Dock.Top); mid.Children.Add(bar);
        DockPanel.SetDock(_input, Dock.Top); mid.Children.Add(_input);
        _table.Height = 190;
        var gv = new GridView();
        foreach (var (h, w, path) in new[] { ("입력", 90, "Input"), ("컨트롤", 180, "Control"), ("오른쪽/누름", 90, "A1"), ("왼쪽/뗌", 80, "A2"), ("길게", 60, "A3"), ("화면", 90, "Disp") })
            gv.Columns.Add(new GridViewColumn { Header = h, Width = w, DisplayMemberBinding = new System.Windows.Data.Binding(path) });
        _table.View = gv;
        _table.SelectionChanged += (_, _) => MappingSelected();
        DockPanel.SetDock(_table, Dock.Top); mid.Children.Add(_table);
        mid.Children.Add(BuildEditor());
        dcs.Children.Add(CardBox(mid));

        var right = new DockPanel();
        var head = new TextBlock { Text = "F/A-18C 컨트롤 검색", FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(head, Dock.Top); right.Children.Add(head);
        _search.ToolTip = "예: cont ctl ddi";
        _search.TextChanged += (_, _) => FillControls();
        _search.Margin = new Thickness(0, 0, 0, 8);
        DockPanel.SetDock(_search, Dock.Top); right.Children.Add(_search);
        DockPanel.SetDock(_ctlInfo, Dock.Bottom); right.Children.Add(_ctlInfo);
        right.Children.Add(_ctlList);
        _ctlList.SelectionChanged += (_, _) => ControlSelected();
        _ctlList.MouseDoubleClick += (_, _) => Assign();
        var rightCard = CardBox(right);
        Grid.SetColumn(rightCard, 2); dcs.Children.Add(rightCard);
        pages.Children.Add(dcs);

        // ---- macro page
        _macros = new MacroPanel(app.Macros);
        pages.Children.Add(_macros);

        void ShowMode()
        {
            bool macro = app.Macros.MacroMode;
            dcsMode.Style = (Style)FindResource(macro ? "Nav" : "NavOn");
            macroMode.Style = (Style)FindResource(macro ? "NavOn" : "Nav");
            dcsMode.Content = _ctl.HasDcsBios ? "✈  DCS World" : "🔒  DCS World (설치 필요)";
            dcsMode.Opacity = _ctl.HasDcsBios ? 1 : 0.55;
            title.Text = macro ? "매크로" : "DCS World";
            sub.Text = macro ? "바꾸면 바로 저장·적용됩니다. 맵퍼가 앞에 있을 때는 실행하지 않습니다." : "FM-1 입력을 F/A-18C 조작에 연결합니다.";
            if (!macro && _macros.Visibility == Visibility.Visible) _macros.Leave();
            if (macro && _macros.Visibility != Visibility.Visible) _macros.Refresh();
            _macros.Visibility = macro ? Visibility.Visible : Visibility.Collapsed;
            dcs.Visibility = run.Visibility = stop.Visibility = _bios.Visibility = macro ? Visibility.Collapsed : Visibility.Visible;
        }
        _macros.Visibility = Visibility.Collapsed;
        _showMode = ShowMode;
        ShowMode();
        app.Macros.ModeChanged += () => Dispatcher.BeginInvoke(ShowMode);
        return root;
    }

    private MacroPanel _macros = null!;

    /// <summary>Keep macro edits when the app quits.</summary>
    public void SaveMacros()
    {
        if (_macros.Visibility == Visibility.Visible) _macros.Leave();
    }

    private UIElement BuildEditor()
    {
        static Grid Form()
        {
            var f = new Grid();
            f.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            f.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            return f;
        }
        var g = Form();            // what the input does
        var screen = Form();       // what the FM-1 shows
        int r = 0;
        foreach (var (key, label) in new[] { ("clockwise", "오른쪽으로 돌림"), ("counterclockwise", "왼쪽으로 돌림"), ("press", "누름"), ("release", "뗌"), ("long_press", "길게 누름") })
        {
            var cb = new ComboBox { ItemsSource = ActionNames };
            cb.SelectionChanged += (_, _) => EditChanged();
            _act[key] = cb;
            Row(g, r++, label, cb);
        }
        _step.ItemsSource = Enumerable.Range(1, 16).ToList();
        _step.SelectionChanged += (_, _) => EditChanged();
        Row(g, r++, "한 칸에 (xN)", _step);
        _setValue.TextChanged += (_, _) => EditChanged();
        Row(g, r++, "SET 값", _setValue);
        _invert.Checked += (_, _) => EditChanged(); _invert.Unchecked += (_, _) => EditChanged();
        Row(g, r++, "", _invert);
        r = 0;
        _show.Checked += (_, _) => EditChanged(); _show.Unchecked += (_, _) => EditChanged();
        Row(screen, r++, "", _show);
        ScreenText.AsciiOnly(_label);
        _label.TextChanged += (_, _) => EditChanged();
        Row(screen, r++, "화면 이름", _label);
        ScreenText.AsciiOnly(_unit);
        _unit.TextChanged += (_, _) => EditChanged();
        Row(screen, r++, "단위", _unit);
        _mode.ItemsSource = Modes;
        _mode.SelectionChanged += (_, _) => EditChanged();
        Row(screen, r++, "표시 방식", _mode);
        _hold.TextChanged += (_, _) => EditChanged();
        Row(screen, r++, "유지 (초)", _hold);
        var two = new Grid();
        two.ColumnDefinitions.Add(new ColumnDefinition());
        two.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        two.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(screen, 2);
        g.VerticalAlignment = screen.VerticalAlignment = VerticalAlignment.Top;
        two.Children.Add(g); two.Children.Add(screen);
        return new GroupBox
        {
            Header = "선택한 매핑", Margin = new Thickness(0, 12, 0, 0),
            Content = new ScrollViewer { Content = two, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
        };
    }

    // ---- refresh -----------------------------------------------------------------------------------------------------------------------

    private void RefreshAll()
    {
        RefreshStatus();
        RefreshDevices();
        RefreshTable();
        if (_ctl.PendingLearn is { } p && p.Uid == _uid) _input.Text = $"입력: {p.Type} {p.Id}  (오른쪽에서 컨트롤을 고른 뒤 「지정」)";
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
        _devs.Inlines.Add(new System.Windows.Documents.Run("● ") { Foreground = online > 0 ? Res("Accent") : Res("FgDisabled") });
        _devs.Inlines.Add(online > 0 ? $"연결됨 {online}" : "연결 안 됨");
        _devs.Inlines.Add("  ·  ");
        if (((App)Application.Current).Macros.MacroMode) _devs.Inlines.Add("매크로");
        else if (_ctl.Runtime.Engine.Running)
            _devs.Inlines.Add(new System.Windows.Documents.Run("RUNNING") { FontWeight = FontWeights.Bold, Foreground = (Brush)new BrushConverter().ConvertFromString("#3a8a2a")! });
        else _devs.Inlines.Add("stopped");
        if (_ctl.PendingLearn is { } p && p.Uid == _uid && _input.Text.StartsWith("배우는 중")) _input.Text = $"입력: {p.Type} {p.Id}  (오른쪽에서 컨트롤을 고른 뒤 「지정」)";
        var rows = _ctl.Devices();
        if (_devList.Items.Count != rows.Count || rows.Select((r, i) => DevText(r) != (string)((ListBoxItem)_devList.Items[i]).Content).Any())
            RefreshDevices();
    }

    private static string DevText(DeviceRow r) => r.State == "online" ? r.Alias : $"{r.Alias}  (꺼짐)";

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
        if (_table.SelectedItem is null && _table.Items.Count > 0) _table.SelectedIndex = 0;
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
        _input.Text = "배우는 중... FM-1의 버튼을 누르거나 노브를 돌리세요";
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
