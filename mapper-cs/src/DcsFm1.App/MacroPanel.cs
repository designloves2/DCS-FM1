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
            Text = "① FM-1을 눌러서 줄 추가  ②  줄을 고르고 아래에서 「키·마우스 눌러 입력」, 「녹화」, 또는 목록에서 골라 넣기  (PRESETS 노브는 FM-1 목록 넘기기, MASTER는 시스템 볼륨 전용)",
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
        row.Children.Add(new TextBlock { Text = "바꾸면 바로 저장·적용됩니다. 맵퍼 창이 앞에 있을 때는 실행하지 않으니 다른 앱에서 눌러 보세요.", VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6, 0, 0, 0) });
        bottom.Children.Add(row);
        bottom.Children.Add(BuildBuilder());
        bottom.Children.Add(_status);
        DockPanel.SetDock(bottom, Dock.Bottom); root.Children.Add(bottom);

        var input = Column("입력", nameof(MacroBinding.Input), 220, readOnly: true);
        ((Binding)input.Binding).Converter = new InputNames();
        ((Binding)input.Binding).Mode = BindingMode.OneWay;
        _grid.Columns.Add(input);
        var label = Column("FM-1 화면 이름 (영문)", nameof(MacroBinding.Label), 180);
        _grid.Columns.Add(label);
        _grid.PreparingCellForEdit += (_, e) => { if (e.Column == label && e.EditingElement is TextBox box) ScreenText.AsciiOnly(box); };
        _grid.Columns.Add(Column("동작", nameof(MacroBinding.Action), 0, readOnly: true));
        _grid.Columns.Add(Column("속도(배)", nameof(MacroBinding.Repeat), 80, readOnly: true));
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
        _grid.SelectionChanged += (_, _) => StopHook();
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
        StopHook();
        _mac.Learn(null);
        Commit();
    }

    // ---- making an action without typing it ---------------------------------------------------------------------------

    private readonly Button _scan = new() { Content = "⌨ 키·마우스 눌러 입력", Margin = new Thickness(6, 0, 6, 0), Padding = new Thickness(12, 4, 12, 4) };
    private readonly Button _record = new() { Content = "● 녹화 시작", Margin = new Thickness(6, 0, 6, 0), Padding = new Thickness(12, 4, 12, 4) };
    private readonly CheckBox _waits = new() { Content = "시간 간격도", IsChecked = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 0) };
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

    private UIElement BuildBuilder()
    {
        var box = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };

        var auto = new WrapPanel();
        _scan.Click += (_, _) => Scan();
        _record.Click += (_, _) => Record();
        auto.Children.Add(_scan); auto.Children.Add(_record); auto.Children.Add(_waits); auto.Children.Add(_positions);
        box.Children.Add(auto);

        var trigger = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        trigger.Children.Add(new TextBlock { Text = "누르는 방식", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) });
        trigger.Children.Add(Btn("짧게", () => SetPress("")));
        trigger.Children.Add(Btn("길게", () => SetPress("long")));
        trigger.Children.Add(Btn("두 번", () => SetPress("double")));
        trigger.Children.Add(new TextBlock { Text = "※ 버튼을 누른 채 다른 것을 조작해 추가하면 조합 트리거가 됩니다.", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) });
        trigger.Children.Add(Btn("줄 복제", () =>
        {
            if (Selected() is not { } b || !b.Input.StartsWith("button")) { _status.Text = "버튼 줄을 고른 뒤 복제하면 길게/두 번 동작을 따로 만들 수 있습니다."; return; }
            var how = new[] { "long", "double", "" }.FirstOrDefault(h => _rows.All(r => r.Input != MacroInput.WithPress(b.Input, h)));
            if (how is null) return;
            var copy = new MacroBinding { Input = MacroInput.WithPress(b.Input, how), Label = b.Label };
            _rows.Add(copy);
            _grid.SelectedItem = copy;
        }));
        box.Children.Add(trigger);

        var pick = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        var mods = new[] { ("Ctrl", "ctrl"), ("Shift", "shift"), ("Alt", "alt"), ("Win", "win") }
            .Select(m => new CheckBox { Content = m.Item1, Tag = m.Item2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 4, 0) }).ToList();
        foreach (var m in mods) pick.Children.Add(m);
        var key = new ComboBox { MinWidth = 180, Margin = new Thickness(6, 0, 6, 0), ItemsSource = KeyChoices().ToList(), SelectedIndex = 0 };
        var held = new CheckBox { Content = "누르는 동안 유지", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        pick.Children.Add(key); pick.Children.Add(held);
        pick.Children.Add(Btn("추가", () =>
        {
            var parts = mods.Where(m => m.IsChecked == true).Select(m => (string)m.Tag).ToList();
            if (key.SelectedItem is Choice { Token.Length: > 0 } c) parts.Add(c.Token);
            if (parts.Count == 0) { _status.Text = "조합 키나 키를 하나 고르세요."; return; }
            string chord = string.Join('+', parts);
            if (held.IsChecked == true) SetAction("hold " + chord);
            else AddStep(chord);
        }));
        box.Children.Add(pick);

        var knob = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        knob.Children.Add(new TextBlock { Text = "노브 한 번에", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 0) });
        var pair = new ComboBox
        {
            MinWidth = 220, Margin = new Thickness(0, 0, 6, 0), SelectedIndex = 0,
            ItemsSource = new Pair[]
            {
                new("볼륨", "VOLUME", "volup", "voldown"), new("화면 밝기", "BRIGHT", "brightness_up", "brightness_down"),
                new("스크롤", "SCROLL", "scroll_down", "scroll_up"), new("확대/축소", "ZOOM", "ctrl+scroll_up", "ctrl+scroll_down"),
                new("곡 넘기기", "TRACK", "nexttrack", "prevtrack"), new("탭 전환", "TAB", "ctrl+tab", "ctrl+shift+tab"),
                new("실행 취소/다시", "UNDO", "ctrl+y", "ctrl+z"),
            },
        };
        knob.Children.Add(pair);
        knob.Children.Add(Btn("이 노브에 넣기", () => SetKnob((Pair)pair.SelectedItem)));
        box.Children.Add(knob);

        var speed = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        speed.Children.Add(new TextBlock { Text = "노브 속도 (한 칸에 몇 번)", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) });
        foreach (int n in new[] { 1, 2, 3, 5, 10 }) speed.Children.Add(Btn($"{n}배", () => SetSpeed(n)));
        box.Children.Add(speed);

        var special = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        special.Children.Add(new TextBlock { Text = "특수 조합", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 0) });
        var preset = new ComboBox
        {
            MinWidth = 260, Margin = new Thickness(0, 0, 6, 0), SelectedIndex = 0,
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
        special.Children.Add(preset);
        special.Children.Add(Btn("넣기", () => AddStep(((Choice)preset.SelectedItem).Token)));
        box.Children.Add(special);

        var extra = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        var wait = new ComboBox { Margin = new Thickness(6, 0, 6, 0), ItemsSource = new[] { 100, 200, 300, 500, 1000, 2000, 3000 }, SelectedIndex = 0 };
        extra.Children.Add(wait);
        extra.Children.Add(Btn("ms 기다리기 추가", () => AddStep($"wait {wait.SelectedItem}")));
        var text = new TextBox { MinWidth = 220, Margin = new Thickness(12, 0, 6, 0) };
        extra.Children.Add(text);
        extra.Children.Add(Btn("글자 입력 추가", () => { if (text.Text.Length > 0) AddStep("text " + text.Text); }));
        extra.Children.Add(Btn("마지막 단계 지우기", RemoveLast));
        extra.Children.Add(Btn("동작 비우기", () => SetAction("")));
        box.Children.Add(extra);

        var open = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        open.Children.Add(Btn("앱·파일 열기 추가...", () =>
        {
            if (Selected() is null) return;
            var d = new Microsoft.Win32.OpenFileDialog { Filter = "All|*.*" };
            if (d.ShowDialog() == true) AddStep("open " + d.FileName);
        }));
        var address = new TextBox { MinWidth = 260, Margin = new Thickness(6, 0, 6, 0), ToolTip = "https://..." };
        open.Children.Add(address);
        open.Children.Add(Btn("웹 주소 열기 추가", () => { if (address.Text.Trim().Length > 0) AddStep("open " + address.Text.Trim()); }));
        box.Children.Add(open);
        return box;
    }

    private sealed record Pair(string Name, string Label, string Right, string Left) { public override string ToString() => Name; }

    /// <summary>Set both turn directions of the selected knob (encoder, or the MASTER pot) at once.</summary>
    private void SetKnob(Pair pair)
    {
        if (Selected() is not { } b) return;
        var (input, layer) = MacroInput.Split(b.Input);
        var p = input.Split(':');
        if (p.Length < 3 || p[0] is not ("encoder" or "pot")) { _status.Text = "노브 줄을 고르세요 (「FM-1을 눌러서 추가」 후 노브를 돌리면 생깁니다)."; return; }
        _grid.CommitEdit(DataGridEditingUnit.Row, true);
        var (right, left) = p[0] == "pot" ? ("up", "down") : ("cw", "ccw");
        foreach (var (direction, action) in new[] { (right, pair.Right), (left, pair.Left) })
        {
            string name = $"{p[0]}:{p[1]}:{direction}" + (layer.Length > 0 ? "@" + layer : "");
            var row = _rows.FirstOrDefault(r => r.Input == name);
            if (row is null) _rows.Add(row = new MacroBinding { Input = name });
            row.Action = action;
            if (row.Label.Length == 0) row.Label = pair.Label;
        }
        _grid.Items.Refresh();
        if (Commit()) _status.Text = $"{pair.Name}: 오른쪽·왼쪽 모두 넣었습니다.";
    }

    /// <summary>Speed of the selected knob, both directions.</summary>
    private void SetSpeed(int times)
    {
        if (Selected() is not { } b) return;
        var (input, layer) = MacroInput.Split(b.Input);
        var p = input.Split(':');
        if (p.Length < 3 || p[0] is not ("encoder" or "pot")) { _status.Text = "속도는 노브 줄에만 설정됩니다."; return; }
        _grid.CommitEdit(DataGridEditingUnit.Row, true);
        foreach (var r in _rows)
        {
            var (other, otherLayer) = MacroInput.Split(r.Input);
            if (otherLayer == layer && other.StartsWith($"{p[0]}:{p[1]}:")) r.Repeat = times;
        }
        _grid.Items.Refresh();
        if (Commit()) _status.Text = $"이 노브: 한 칸에 {times}번";
    }

    private MacroBinding? Selected()
    {
        var row = _grid.SelectedItem as MacroBinding;
        if (row is null) _status.Text = "먼저 표에서 줄을 고르세요. 줄이 없으면 「FM-1을 눌러서 추가」를 누르세요.";
        return row;
    }

    private void SetAction(string action, MacroBinding? row = null)
    {
        if ((row ?? Selected()) is not { } b) return;
        _grid.CommitEdit(DataGridEditingUnit.Row, true);
        b.Action = action;
        _grid.Items.Refresh();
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

    private sealed class InputNames : IValueConverter
    {
        public object Convert(object value, Type t, object p, System.Globalization.CultureInfo c) => MacroInput.Describe(value as string ?? "");
        public object ConvertBack(object value, Type t, object p, System.Globalization.CultureInfo c) => Binding.DoNothing;
    }

    private void SetPress(string how)
    {
        if (Selected() is not { } b) return;
        string input = MacroInput.WithPress(b.Input, how);
        if (input == b.Input) { if (!b.Input.StartsWith("button")) _status.Text = "길게/두 번은 버튼과 건반에만 됩니다."; return; }
        _grid.CommitEdit(DataGridEditingUnit.Row, true);
        if (_rows.Any(r => r != b && r.Input == input)) { _status.Text = $"{MacroInput.Describe(input)} 줄이 이미 있습니다."; return; }
        b.Input = input;
        _grid.Items.Refresh();
        if (Commit()) _status.Text = MacroInput.Describe(input);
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
        _mac.Paint(rebuild: true);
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
