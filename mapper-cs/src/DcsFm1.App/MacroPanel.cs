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
    private readonly ComboBox _apps = new() { MinWidth = 180 };
    private readonly ComboBox _running = new() { MinWidth = 150 };
    private readonly ListBox _list = new() { Background = System.Windows.Media.Brushes.Transparent, BorderThickness = new Thickness(0) };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private ObservableCollection<MacroBinding> _rows = [];
    private AppMacros? _app;

    // the editor on the right shows the selected line
    private readonly TextBlock _title = new() { FontSize = 18, FontWeight = FontWeights.Bold };
    private readonly TextBox _label = new() { MaxLength = 16, FontSize = 14 };
    private readonly TextBlock _action = new() { FontSize = 16, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _editor = new();
    private readonly TextBlock _empty = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _pressRow = new(), _knobTab = new(), _keyTab = new(), _moreTab = new();
    private readonly RadioButton _keySeg = new() { Content = "단축키·마우스", IsChecked = true }, _knobSeg = new() { Content = "노브" }, _moreSeg = new() { Content = "앱·글자·대기" };
    private bool _loading;

    public MacroPanel(MacroController mac)
    {
        _mac = mac;
        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 380 });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(440) });

        // ---- left: which app, and its lines
        var left = new DockPanel();
        var top = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        _apps.Margin = new Thickness(0, 0, 6, 0);
        top.Children.Add(_apps);
        top.Children.Add(Btn("삭제", RemoveApp));
        _running.Margin = new Thickness(18, 0, 6, 0); _running.ToolTip = "실행 중인 앱";
        top.Children.Add(_running);
        top.Children.Add(Btn("＋ 앱 추가", AddApp));
        DockPanel.SetDock(top, Dock.Top); left.Children.Add(top);

        var add = Btn("＋  FM-1을 눌러서 추가", LearnOne);
        add.Style = (Style)FindResource("Primary"); add.Padding = new Thickness(14, 11, 14, 11); add.Margin = new Thickness(0, 10, 6, 0);
        DockPanel.SetDock(add, Dock.Bottom); left.Children.Add(add);

        _list.ItemContainerStyle = (Style)FindResource("CardRow");
        _list.ItemTemplate = (DataTemplate)FindResource("BindingRow");
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        left.Children.Add(_list);
        root.Children.Add(left);

        // ---- right: the editor
        BuildEditor();
        _empty.Text = "왼쪽에서 줄을 고르거나\n「FM-1을 눌러서 추가」를 누르세요.\n\nPRESETS 노브 = FM-1 목록 넘기기\nMASTER = 시스템 볼륨";
        _empty.Foreground = (System.Windows.Media.Brush)FindResource("Muted");
        var right = new DockPanel();
        _status.Foreground = (System.Windows.Media.Brush)FindResource("Accent");
        _status.Margin = new Thickness(0, 10, 0, 0);
        DockPanel.SetDock(_status, Dock.Bottom); right.Children.Add(_status);
        var holder = new Grid();
        holder.Children.Add(new ScrollViewer { Content = _editor, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 8, 0) });
        holder.Children.Add(_empty);
        right.Children.Add(holder);
        var card = new Border { Background = (System.Windows.Media.Brush)FindResource("Card"), CornerRadius = new CornerRadius(14), Padding = new Thickness(18), Child = right };
        Grid.SetColumn(card, 2); root.Children.Add(card);
        Content = root;

        _apps.SelectionChanged += (_, _) => ShowApp();
        _running.DropDownOpened += (_, _) => FillRunning();
        _list.SelectionChanged += (_, _) => { StopHook(); ShowSelected(); };
        FillApps(_mac.Profile.Apps.FirstOrDefault()?.Process);
        ShowSelected();
    }

    private void ShowSelected()
    {
        var b = _list.SelectedItem as MacroBinding;
        _editor.Visibility = b is null ? Visibility.Collapsed : Visibility.Visible;
        _empty.Visibility = b is null ? Visibility.Visible : Visibility.Collapsed;
        if (b is null) return;
        _loading = true;
        _title.Text = MacroInput.Describe(b.Input);
        if (_label.Text != b.Label) _label.Text = b.Label;
        _action.Text = b.Action.Length > 0 ? b.Action : "아직 동작이 없습니다";
        _action.Opacity = b.Action.Length > 0 ? 1 : 0.5;
        var kind = MacroInput.Split(b.Input).Base.Split(':')[0];
        bool knob = kind is "encoder" or "pot";
        _pressRow.Visibility = kind == "button" ? Visibility.Visible : Visibility.Collapsed;
        _knobSeg.Visibility = knob ? Visibility.Visible : Visibility.Collapsed;
        if (!knob && _knobSeg.IsChecked == true) _keySeg.IsChecked = true;
        _loading = false;
    }

    private void RefreshList()
    {
        _list.Items.Refresh();
        ShowSelected();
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
        StopHook();
        _mac.Learn(null);
        Commit();
    }

    // ---- making an action without typing it ---------------------------------------------------------------------------

    private readonly Button _scan = new() { Content = "⌨ 키·마우스 눌러 입력" };
    private readonly Button _record = new() { Content = "● 녹화 시작" };
    private readonly CheckBox _waits = new() { Content = "시간 간격도", IsChecked = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
    private readonly CheckBox _positions = new() { Content = "클릭 위치도", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 0) };
    private InputHook? _hook;
    private MacroBinding? _target;

    private sealed record Choice(string Name, string Token) { public override string ToString() => Name; }

    private static IEnumerable<Choice> KeyChoices()
    {
        Choice[] mouse =
        [
            new("(없음: 조합 키만)", ""), new("마우스 왼쪽 클릭", "click"), new("마우스 오른쪽 클릭", "rclick"), new("마우스 가운데 클릭", "mclick"),
            new("마우스 더블 클릭", "dblclick"), new("마우스 뒤로 버튼", "back"), new("마우스 앞으로 버튼", "forward"), new("휠 위로", "scroll_up"), new("휠 아래로", "scroll_down"), new("휠 왼쪽", "scroll_left"), new("휠 오른쪽", "scroll_right"),
            new("Enter", "enter"), new("Esc", "esc"), new("Tab", "tab"), new("Space", "space"), new("Backspace", "backspace"), new("Delete", "delete"),
            new("Insert", "insert"), new("Home", "home"), new("End", "end"), new("Page Up", "pageup"), new("Page Down", "pagedown"),
            new("← 화살표", "left"), new("→ 화살표", "right"), new("↑ 화살표", "up"), new("↓ 화살표", "down"), new("Print Screen", "printscreen"),
            new("볼륨 올림", "volup"), new("볼륨 내림", "voldown"), new("음소거", "mute"), new("재생/일시정지", "playpause"),
            new("다음 곡", "nexttrack"), new("이전 곡", "prevtrack"), new("한/영", "hangul"),
        ];
        foreach (var c in mouse) yield return c;
        for (char k = 'a'; k <= 'z'; k++) yield return new Choice(char.ToUpper(k).ToString(), k.ToString());
        for (char k = '0'; k <= '9'; k++) yield return new Choice(k.ToString(), k.ToString());
        for (int i = 1; i <= 24; i++) yield return new Choice("F" + i, "f" + i);
        foreach (var k in new[] { "-", "=", "[", "]", ";", "'", "comma", ".", "/", "\\", "`" }) yield return new Choice(k == "comma" ? "," : k, k);
        for (char k = '0'; k <= '9'; k++) yield return new Choice("숫자패드 " + k, "num" + k);
    }

    private TextBlock Caption(string text) => new() { Text = text, Foreground = (System.Windows.Media.Brush)FindResource("Muted"), Margin = new Thickness(0, 16, 0, 6) };

    private static WrapPanel Line(params UIElement[] items)
    {
        var w = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        foreach (var i in items)
        {
            if (i is FrameworkElement f) f.Margin = new Thickness(0, 0, 6, 0);
            w.Children.Add(i);
        }
        return w;
    }

    private void BuildEditor()
    {
        var head = new DockPanel();
        var del = Btn("삭제", DeleteRow);
        DockPanel.SetDock(del, Dock.Right); head.Children.Add(del); head.Children.Add(_title);
        _editor.Children.Add(head);

        _editor.Children.Add(Caption("FM-1 화면 이름 (영문)"));
        ScreenText.AsciiOnly(_label);
        _label.TextChanged += (_, _) =>
        {
            if (_loading || _list.SelectedItem is not MacroBinding b) return;
            b.Label = _label.Text;
            _list.Items.Refresh();
        };
        _label.LostFocus += (_, _) => Commit();
        _editor.Children.Add(_label);

        // how the button is pressed
        _pressRow.Children.Add(Caption("누르는 방식"));
        _pressRow.Children.Add(Line(Btn("짧게", () => SetPress("")), Btn("길게", () => SetPress("long")), Btn("두 번", () => SetPress("double")), Btn("이 버튼에 동작 하나 더", Duplicate)));
        _editor.Children.Add(_pressRow);

        _editor.Children.Add(Caption("동작"));
        var box = new StackPanel();
        box.Children.Add(_action);
        var tools = Line(Btn("마지막 단계 지우기", RemoveLast), Btn("비우기", () => SetAction("")));
        tools.Margin = new Thickness(0, 10, 0, 0);
        box.Children.Add(tools);
        _editor.Children.Add(new Border { Background = (System.Windows.Media.Brush)FindResource("Base"), CornerRadius = new CornerRadius(10), Padding = new Thickness(14), Child = box });

        _scan.Style = (Style)FindResource("Primary");
        _scan.Padding = _record.Padding = new Thickness(16, 10, 16, 10);
        _scan.Click += (_, _) => Scan();
        _record.Click += (_, _) => Record();
        var capture = Line(_scan, _record);
        capture.Margin = new Thickness(0, 10, 0, 6);
        _editor.Children.Add(capture);
        _editor.Children.Add(Line(_waits, _positions));

        // tabs
        var segs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 12) };
        foreach (var (seg, tab) in new[] { (_keySeg, _keyTab), (_knobSeg, _knobTab), (_moreSeg, _moreTab) })
        {
            seg.Style = (Style)FindResource("Seg");
            seg.Checked += (_, _) => { _keyTab.Visibility = _knobTab.Visibility = _moreTab.Visibility = Visibility.Collapsed; tab.Visibility = Visibility.Visible; };
            segs.Children.Add(seg);
        }
        _knobTab.Visibility = _moreTab.Visibility = Visibility.Collapsed;
        _editor.Children.Add(segs);
        _editor.Children.Add(_keyTab); _editor.Children.Add(_knobTab); _editor.Children.Add(_moreTab);

        var mods = new[] { ("Ctrl", "ctrl"), ("Shift", "shift"), ("Alt", "alt"), ("Win", "win") }
            .Select(m => new System.Windows.Controls.Primitives.ToggleButton { Content = m.Item1, Tag = m.Item2, Style = (Style)FindResource("Chip") }).ToList();
        var chips = new WrapPanel();
        foreach (var m in mods) chips.Children.Add(m);
        _keyTab.Children.Add(chips);
        var key = new ComboBox { MinWidth = 210, ItemsSource = KeyChoices().ToList(), SelectedIndex = 0 };
        var held = new CheckBox { Content = "누르는 동안 유지", VerticalAlignment = VerticalAlignment.Center };
        _keyTab.Children.Add(Line(key, Btn("추가", () =>
        {
            var parts = mods.Where(m => m.IsChecked == true).Select(m => (string)m.Tag).ToList();
            if (key.SelectedItem is Choice { Token.Length: > 0 } c) parts.Add(c.Token);
            if (parts.Count == 0) { _status.Text = "조합 키나 키를 하나 고르세요."; return; }
            string chord = string.Join('+', parts);
            if (held.IsChecked == true) SetAction("hold " + chord);
            else AddStep(chord);
        })));
        _keyTab.Children.Add(Line(held));

        var preset = new ComboBox
        {
            MinWidth = 290, SelectedIndex = 0,
            ItemsSource = new Choice[]
            {
                new("Shift + 우클릭", "shift+rclick"), new("Ctrl + 클릭", "ctrl+click"), new("Alt + 클릭", "alt+click"), new("Ctrl + 휠 위 (확대)", "ctrl+scroll_up"),
                new("Ctrl + 휠 아래 (축소)", "ctrl+scroll_down"), new("Win + D (바탕화면)", "win+d"), new("Win + E (탐색기)", "win+e"),
                new("Win + Shift + S (화면 캡처)", "win+shift+s"), new("Win + V (클립보드 기록)", "win+v"), new("Win + Tab (작업 보기)", "win+tab"),
                new("Alt + Tab (앱 전환)", "alt+tab"), new("Alt + F4 (창 닫기)", "alt+f4"), new("Ctrl + Shift + Esc (작업 관리자)", "ctrl+shift+esc"),
                new("화면 잠금 (Win + L 대신)", "lock"),
                new("볼륨 올림", "volup"), new("볼륨 내림", "voldown"), new("음소거", "mute"), new("재생/일시정지", "playpause"), new("정지", "mediastop"),
                new("화면 밝게", "brightness_up"), new("화면 어둡게", "brightness_down"), new("브라우저 뒤로", "browserback"), new("새로고침", "refresh"),
                new("창 왼쪽 절반", "win+left"), new("창 오른쪽 절반", "win+right"), new("창 최대화", "win+up"), new("창 최소화/복원", "win+down"),
                new("창을 다른 모니터로", "win+shift+right"), new("다음 가상 데스크톱", "ctrl+win+right"), new("이전 가상 데스크톱", "ctrl+win+left"),
                new("실행 취소 3번", "ctrl+z x3"), new("드래그 오른쪽 200", "drag 200 0"),
            },
        };
        _keyTab.Children.Add(Caption("자주 쓰는 조합"));
        _keyTab.Children.Add(Line(preset, Btn("넣기", () => AddStep(((Choice)preset.SelectedItem).Token))));

        var pair = new ComboBox
        {
            MinWidth = 220, SelectedIndex = 0,
            ItemsSource = new Pair[]
            {
                new("볼륨", "VOLUME", "volup", "voldown"), new("화면 밝기", "BRIGHT", "brightness_up", "brightness_down"),
                new("스크롤", "SCROLL", "scroll_down", "scroll_up"), new("확대/축소", "ZOOM", "ctrl+scroll_up", "ctrl+scroll_down"),
                new("곡 넘기기", "TRACK", "nexttrack", "prevtrack"), new("탭 전환", "TAB", "ctrl+tab", "ctrl+shift+tab"),
                new("실행 취소/다시", "UNDO", "ctrl+y", "ctrl+z"),
            },
        };
        _knobTab.Children.Add(Caption("왼쪽·오른쪽을 한 번에"));
        _knobTab.Children.Add(Line(pair, Btn("이 노브에 넣기", () => SetKnob((Pair)pair.SelectedItem))));
        _knobTab.Children.Add(Caption("속도 (한 칸에 몇 번)"));
        _knobTab.Children.Add(Line([.. new[] { 1, 2, 3, 5, 10 }.Select(n => (UIElement)Btn($"{n}배", () => SetSpeed(n)))]));

        var text = new TextBox { Width = 250 };
        _moreTab.Children.Add(Caption("글자 입력"));
        _moreTab.Children.Add(Line(text, Btn("추가", () => { if (text.Text.Length > 0) AddStep("text " + text.Text); })));
        _moreTab.Children.Add(Caption("앱·파일·웹 주소 열기"));
        var address = new TextBox { Width = 250, ToolTip = "https://..." };
        _moreTab.Children.Add(Line(address, Btn("주소 추가", () => { if (address.Text.Trim().Length > 0) AddStep("open " + address.Text.Trim()); })));
        _moreTab.Children.Add(Line(Btn("앱·파일 골라서 추가...", () =>
        {
            var d = new Microsoft.Win32.OpenFileDialog { Filter = "All|*.*" };
            if (d.ShowDialog() == true) AddStep("open " + d.FileName);
        })));
        _moreTab.Children.Add(Caption("기다리기 (ms)"));
        var wait = new ComboBox { Width = 100, ItemsSource = new[] { 100, 200, 300, 500, 1000, 2000, 3000 }, SelectedIndex = 0 };
        _moreTab.Children.Add(Line(wait, Btn("추가", () => AddStep($"wait {wait.SelectedItem}"))));
    }

    private void Duplicate()
    {
        if (Selected() is not { } b) return;
        var how = new[] { "long", "double", "" }.FirstOrDefault(h => _rows.All(r => r.Input != MacroInput.WithPress(b.Input, h)));
        if (how is null) return;
        var copy = new MacroBinding { Input = MacroInput.WithPress(b.Input, how), Label = b.Label };
        _rows.Add(copy);
        _list.SelectedItem = copy;
    }

    private sealed record Pair(string Name, string Label, string Right, string Left) { public override string ToString() => Name; }

    /// <summary>Set both turn directions of the selected knob (encoder, or the MASTER pot) at once.</summary>
    private void SetKnob(Pair pair)
    {
        if (Selected() is not { } b) return;
        var (input, layer) = MacroInput.Split(b.Input);
        var p = input.Split(':');
        if (p.Length < 3 || p[0] is not ("encoder" or "pot")) { _status.Text = "노브 줄을 고르세요 (「FM-1을 눌러서 추가」 후 노브를 돌리면 생깁니다)."; return; }
        var (right, left) = p[0] == "pot" ? ("up", "down") : ("cw", "ccw");
        foreach (var (direction, action) in new[] { (right, pair.Right), (left, pair.Left) })
        {
            string name = $"{p[0]}:{p[1]}:{direction}" + (layer.Length > 0 ? "@" + layer : "");
            var row = _rows.FirstOrDefault(r => r.Input == name);
            if (row is null) _rows.Add(row = new MacroBinding { Input = name });
            row.Action = action;
            if (row.Label.Length == 0) row.Label = pair.Label;
        }
        RefreshList();
        if (Commit()) _status.Text = $"{pair.Name}: 오른쪽·왼쪽 모두 넣었습니다.";
    }

    /// <summary>Speed of the selected knob, both directions.</summary>
    private void SetSpeed(int times)
    {
        if (Selected() is not { } b) return;
        var (input, layer) = MacroInput.Split(b.Input);
        var p = input.Split(':');
        if (p.Length < 3 || p[0] is not ("encoder" or "pot")) { _status.Text = "속도는 노브 줄에만 설정됩니다."; return; }
        foreach (var r in _rows)
        {
            var (other, otherLayer) = MacroInput.Split(r.Input);
            if (otherLayer == layer && other.StartsWith($"{p[0]}:{p[1]}:")) r.Repeat = times;
        }
        RefreshList();
        if (Commit()) _status.Text = $"이 노브: 한 칸에 {times}번";
    }

    private MacroBinding? Selected()
    {
        var row = _list.SelectedItem as MacroBinding;
        if (row is null) _status.Text = "먼저 목록에서 줄을 고르세요. 줄이 없으면 「FM-1을 눌러서 추가」를 누르세요.";
        return row;
    }

    private void SetAction(string action, MacroBinding? row = null)
    {
        if ((row ?? Selected()) is not { } b) return;
        b.Action = action;
        RefreshList();
        if (Commit()) _status.Text = action.Length > 0 ? $"{b.Input}: {action}" : $"{b.Input}: 비웠습니다.";
    }

    /// <summary>"text" swallows the rest of the line, and a hold stands alone: nothing can follow either.</summary>
    private void AddStep(string step)
    {
        if (Selected() is not { } b) return;
        if (b.Action.StartsWith("hold ") || TailStart(b.Action) >= 0)
        { _status.Text = "「유지」와 「글자 입력」 뒤에는 단계를 붙일 수 없습니다. 「마지막 단계 지우기」 후 순서를 바꿔 주세요."; return; }
        SetAction(b.Action.Trim().Length == 0 ? step : b.Action + ", " + step, b);
    }

    /// <summary>Where a "text" or "open" step starts (it takes the rest of the line); -1 when there is none.</summary>
    private static int TailStart(string action)
    {
        if (action.StartsWith("text ") || action.StartsWith("open ")) return 0;
        var at = new[] { action.IndexOf(", text ", StringComparison.Ordinal), action.IndexOf(", open ", StringComparison.Ordinal) }.Where(i => i >= 0).ToList();
        return at.Count > 0 ? at.Min() : -1;
    }

    private void RemoveLast()
    {
        if (Selected() is not { } b) return;
        int text = TailStart(b.Action);
        int cut = text >= 0 ? text : b.Action.LastIndexOf(',');
        SetAction(cut > 0 ? b.Action[..cut] : "", b);
    }

    private void Scan()
    {
        if (Selected() is not { } b) return;
        StopHook();
        _target = b;
        var rec = new MacroRecorder { RecordWaits = false };
        _scan.Content = "누르세요...";
        _status.Text = "원하는 조합을 누르세요 (예: Ctrl+Shift+S, Shift+우클릭, 마우스 옆 버튼).";
        _hook = new InputHook(rec, scanOneKey: true);
        _hook.Changed += () => Dispatcher.BeginInvoke(() =>
        {
            if (_hook is null || _target is not { } row) return;
            StopHook();
            SetAction(rec.Text, row);
        });
    }

    private void Record()
    {
        if (_record.Tag is MacroRecorder done)              // second press: stop
        {
            var row = _target;
            StopHook();
            if (row is not null && done.Count > 0) SetAction(done.Text, row);
            else _status.Text = "녹화된 것이 없습니다.";
            return;
        }
        if (Selected() is not { } b) return;
        StopHook();
        _target = b;
        var rec = new MacroRecorder { RecordWaits = _waits.IsChecked == true, RecordPositions = _positions.IsChecked == true };
        _record.Tag = rec;
        _record.Content = "■ 녹화 정지";
        _status.Text = "녹화 중: 다른 앱으로 가서 그대로 조작한 뒤, 이 창으로 돌아와 「녹화 정지」를 누르세요. (비밀번호는 입력하지 마세요)";
        _hook = new InputHook(rec, scanOneKey: false);
        _hook.Changed += () => Dispatcher.BeginInvoke(() => { if (_record.Tag == rec) _status.Text = $"녹화 중: {rec.Text}"; });
    }

    private void StopHook()
    {
        _hook?.Dispose();
        _hook = null;
        _target = null;
        _record.Tag = null;
        _record.Content = "● 녹화 시작";
        _scan.Content = "⌨ 키·마우스 눌러 입력";
    }

    private void SetPress(string how)
    {
        if (Selected() is not { } b) return;
        string input = MacroInput.WithPress(b.Input, how);
        if (input == b.Input) { if (!b.Input.StartsWith("button")) _status.Text = "길게/두 번은 버튼과 건반에만 됩니다."; return; }
        if (_rows.Any(r => r != b && r.Input == input)) { _status.Text = $"{MacroInput.Describe(input)} 줄이 이미 있습니다."; return; }
        b.Input = input;
        RefreshList();
        if (Commit()) _status.Text = MacroInput.Describe(input);
    }

    private static Button Btn(string text, Action click)
    {
        var b = new Button { Content = text };
        b.Click += (_, _) => click();
        return b;
    }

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
        _list.ItemsSource = _rows;
        _list.SelectedIndex = _rows.Count > 0 ? 0 : -1;
        ShowSelected();
    }

    private void Store()
    {
        if (_app is not null) _app.Bindings = [.. _rows];
    }

    /// <summary>Write the edits to the profile and disk. Lines that cannot be understood are reported (and kept).</summary>
    private bool Commit()
    {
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
        _mac.Paint(rebuild: true);
    }

    private void LearnOne()
    {
        _status.Text = "FM-1의 버튼, 건반을 누르거나 노브를 돌리세요...";
        _mac.Learn(input => Dispatcher.BeginInvoke(() =>
        {
            var row = _rows.FirstOrDefault(r => r.Input == input);
            if (row is null) _rows.Add(row = new MacroBinding { Input = input });
            _list.SelectedItem = row;
            _list.ScrollIntoView(row);
            ShowSelected();
            _status.Text = $"{MacroInput.Describe(input)}: 화면 이름과 동작을 정하세요.";
        }));
    }

    private void DeleteRow()
    {
        if (_list.SelectedItem is MacroBinding b) { _rows.Remove(b); Commit(); ShowSelected(); }
    }
}

/// <summary>Binding input string → what a person reads (used by the row template in the theme).</summary>
public sealed class InputNames : IValueConverter
{
    public object Convert(object value, Type t, object p, System.Globalization.CultureInfo c) => MacroInput.Describe(value as string ?? "");
    public object ConvertBack(object value, Type t, object p, System.Globalization.CultureInfo c) => Binding.DoNothing;
}
