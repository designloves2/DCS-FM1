using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DcsFm1.Core;

namespace DcsFm1.App;

/// <summary>
/// Virtual FM-1 drawn after the real front panel (black body, mint plates, keys and buttons). Port of
/// dcsfm1/gui/virtual_panel.py. Input ids as in the firmware: buttons 1..14, encoders 20..26, MASTER 30, keys 32..58.
/// Mouse: click = press/release (hold 0.6 s = long press); knobs: press and drag UP = clockwise, DOWN = counter-clockwise
/// (the wheel works too).
/// </summary>
public sealed class VirtualPanel : FrameworkElement
{
    private const double W = 870, H = 520;                  // design size
    private const int LongMs = 600;
    private const double DragPx = 8.0, FocusS = 3.0;
    private static readonly int[] WhiteKeys = [0, 2, 4, 6, 7, 9, 11, 12, 14, 16, 18, 19, 21, 23, 24, 26];
    private static readonly int[] BlackKeys = [1, 3, 5, 8, 10, 13, 15, 17, 20, 22, 25];
    private static readonly double[] BlackX = [95, 143, 191, 288, 337, 433, 482, 530, 626, 675, 772];
    private static readonly string[] BlackLabels = ["OP1", "OP2", "OP3", "OP4", "OP5", "OP6", "PIT", "GLO", "MONO", "POLY", ""];
    private static readonly string[] BtnLabels = ["FX", "SEL", "ENV", "LFO", "EDIT", "GLO", "HOME", "SAVE", "ARP", "SEQ", "PLAY\nSTOP", "REC"];
    private static readonly double[] BtnX = [499, 553, 607, 661, 714, 768];

    private static SolidColorBrush B(string hex) { var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!; b.Freeze(); return b; }
    private static readonly Brush Plate = B("#6fd6bd"), KeyMint = B("#a6ecda"), KeyLit = B("#f0fffa"), Ink = B("#0f2b25");
    private static readonly Brush Lime = B("#aaff28"), LimeLight = B("#e6ffa8"), LimeLabel = B("#5f9a1c"), LimeDim = B("#2c4a10"),
                                  LimeTrack = B("#1d3309"), LimeLine = B("#14240a"), Black = B("#000000"), PillBg = B("#0c1606");

    private sealed record Item(string Kind, int Id, string Label, Rect Rect);

    private readonly List<Item> _items = BuildItems();
    private readonly VirtualFm1 _dev;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _anim, _heart, _hold;
    private readonly Dictionary<int, double> _cur = [];           // page -> displayed knob position 0..255 (animated)
    private readonly HashSet<int> _turned = [];
    private Item? _down, _drag;
    private double _dragY, _dragAcc;
    private int _master;

    public VirtualPanel(VirtualFm1 dev)
    {
        _dev = dev;
        _dev.Clock = () => _clock.Elapsed.TotalSeconds;
        _anim = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _anim.Tick += (_, _) => Animate();
        _anim.Start();
        _heart = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };       // like the firmware: a heartbeat every second
        _heart.Tick += (_, _) => _dev.TickHeartbeat(_clock.Elapsed.TotalSeconds);
        _heart.Start();
        _hold = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(LongMs) };
        _hold.Tick += (_, _) => { _hold.Stop(); if (_down is not null) { _dev.LongPress((byte)_down.Id); InvalidateVisual(); } };
        Unloaded += (_, _) => { _anim.Stop(); _heart.Stop(); _hold.Stop(); };
        Focusable = true;
    }

    private static List<Item> BuildItems()
    {
        var it = new List<Item>();
        for (int i = 0; i < BtnLabels.Length; i++)
        {
            double x = BtnX[i % 6], y = i < 6 ? 179 : 232;
            it.Add(new Item("btn", 1 + i, BtnLabels[i], new Rect(x - 22, y - 20, 44, 40)));
        }
        it.Add(new Item("btn", 13, "OCT-", new Rect(87 - 25, 244 - 17, 50, 34)));
        it.Add(new Item("btn", 14, "OCT+", new Rect(154 - 25, 244 - 17, 50, 34)));
        foreach (var (lab, id, x, y) in new (string, int, double, double)[]
                 { ("MASTER", 30, 74, 83), ("SELECT", 20, 166, 83), ("PRESETS", 22, 74, 174), ("ALGORITHM", 21, 166, 174),
                   ("KNOB1", 23, 489, 83), ("KNOB2", 24, 585, 83), ("KNOB3", 25, 682, 83), ("KNOB4", 26, 779, 83) })
            it.Add(new Item(id == 30 ? "pot" : "enc", id, lab, new Rect(x - 23, y - 23, 46, 46)));
        for (int i = 0; i < BlackKeys.Length; i++) it.Add(new Item("key", 32 + BlackKeys[i], BlackLabels[i], new Rect(BlackX[i] - 20, 311, 40, 72)));
        for (int i = 0; i < WhiteKeys.Length; i++) it.Add(new Item("key", 32 + WhiteKeys[i], "", new Rect(70 + i * 48.5 - 20, 395, 40, 78)));
        return it;
    }

    // ---- geometry ------------------------------------------------------------------------------------------------------------

    private double Scale => Math.Min(ActualWidth / W, ActualHeight / H);

    private Point ToDesign(Point p)
    {
        double s = Scale;
        return new Point((p.X - (ActualWidth - W * s) / 2) / s, (p.Y - (ActualHeight - H * s) / 2) / s);
    }

    private Item? Hit(Point p)
    {
        var d = ToDesign(p);
        foreach (var it in _items)
        {
            if (it.Kind is "enc" or "pot")
            {
                var c = new Point(it.Rect.X + it.Rect.Width / 2, it.Rect.Y + it.Rect.Height / 2);
                if (Math.Sqrt((d.X - c.X) * (d.X - c.X) + (d.Y - c.Y) * (d.Y - c.Y)) <= 24) return it;
            }
            else if (it.Rect.Contains(d)) return it;
        }
        return null;
    }

    // ---- mouse -------------------------------------------------------------------------------------------------------------------

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var it = Hit(e.GetPosition(this));
        if (it is null) return;
        if (it.Kind is "btn" or "key")
        {
            _down = it;
            _dev.Press((byte)it.Id);
            _hold.Stop(); _hold.Start();
        }
        else
        {
            _drag = it; _dragY = ToDesign(e.GetPosition(this)).Y; _dragAcc = 0; _turned.Add(it.Id);
        }
        CaptureMouse();
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drag is null) return;
        double y = ToDesign(e.GetPosition(this)).Y;
        _dragAcc += _dragY - y;                          // screen y grows downwards: up = positive
        _dragY = y;
        int steps = (int)(_dragAcc / DragPx);
        if (steps != 0) { _dragAcc -= steps * DragPx; KnobSteps(_drag, steps); }
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag is not null) { _turned.Remove(_drag.Id); _drag = null; }
        if (_down is not null) { _hold.Stop(); _dev.Release((byte)_down.Id); _down = null; }
        ReleaseMouseCapture();
        InvalidateVisual();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        var it = Hit(e.GetPosition(this));
        if (it is not null && it.Kind is "enc" or "pot") KnobSteps(it, e.Delta > 0 ? 1 : -1);
        InvalidateVisual();
    }

    private void KnobSteps(Item it, int steps)
    {
        if (it.Kind == "enc")
        {
            int d = steps > 0 ? 1 : -1;
            for (int i = 0; i < Math.Abs(steps); i++) { _dev.Turn((byte)it.Id, d); _turned.Add(it.Id); }
        }
        else
        {
            _master = Math.Max(0, Math.Min(127, _master + steps * 3));
            _dev.SetPot(_master);
        }
    }

    private void Animate()
    {
        foreach (var (page, u) in _dev.Display)
            if (u.Widget == Msg.WKnob)
            {
                double cur = _cur.GetValueOrDefault(page, u.Pos);
                _cur[page] = Math.Abs(u.Pos - cur) > 0.5 ? cur + (u.Pos - cur) * 0.35 : u.Pos;       // ease toward the target
            }
        InvalidateVisual();
    }

    /// <summary>The page shown big: the one just operated, for FocusS seconds.</summary>
    public int? FocusPage()
    {
        if (_dev.FocusPage is not { } p || _clock.Elapsed.TotalSeconds - _dev.FocusAt > FocusS) return null;
        return _dev.Display.TryGetValue(p, out var u) && u.Widget != 0 && (u.Flags & 2) == 0 ? p : null;
    }

    // ---- painting ------------------------------------------------------------------------------------------------------------------

    private static Pen P(Brush b, double t, PenLineCap cap = PenLineCap.Flat) { var p = new Pen(b, t) { StartLineCap = cap, EndLineCap = cap }; p.Freeze(); return p; }

    private static void Text(DrawingContext dc, string s, Rect r, double px, bool bold, Brush brush,
                             TextAlignment h = TextAlignment.Center, bool vcenter = true, bool wrap = false)
    {
        var ft = new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                                   new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal),
                                   px, brush, 1.0)
        { TextAlignment = h };
        if (wrap) { ft.MaxTextWidth = r.Width; ft.MaxTextHeight = r.Height; }
        else ft.MaxTextWidth = r.Width;
        double y = vcenter ? r.Y + (r.Height - ft.Height) / 2 : r.Y;
        dc.DrawText(ft, new Point(r.X, y));
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(B("#0c0c0e"), null, new Rect(0, 0, ActualWidth, ActualHeight));
        double s = Scale;
        dc.PushTransform(new TranslateTransform((ActualWidth - W * s) / 2, (ActualHeight - H * s) / 2));
        dc.PushTransform(new ScaleTransform(s, s));
        dc.DrawRoundedRectangle(B("#151518"), P(B("#2e2e33"), 2), new Rect(2, 2, W - 4, H - 4), 34, 34);      // black body
        dc.DrawRoundedRectangle(Plate, null, new Rect(466, 148, 338, 116), 14, 14);                              // button block plate
        dc.DrawRoundedRectangle(Plate, null, new Rect(38, 224, 140, 40), 10, 10);                                // OCT plate
        dc.DrawRoundedRectangle(Plate, null, new Rect(34, 292, 800, 200), 30, 30);                               // keyboard plate
        foreach (var it in _items) DrawItem(dc, it);
        DrawScreen(dc);
        dc.Pop(); dc.Pop();
    }

    private void DrawItem(DrawingContext dc, Item it)
    {
        bool held = ReferenceEquals(_down, it);
        var r = it.Rect;
        var c = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
        if (it.Kind is "enc" or "pot")
        {
            bool hot = _turned.Contains(it.Id);
            dc.DrawEllipse(B("#08080a"), P(hot ? Plate : B("#3a3a40"), 3), c, 21, 21);
            double ang = (-90 + (it.Kind == "pot" ? _master / 127.0 * 270 - 135 : 0)) * Math.PI / 180;
            dc.DrawLine(P(B("#dddddd"), 2.5), c, new Point(c.X + 15 * Math.Cos(ang), c.Y + 15 * Math.Sin(ang)));
            Text(dc, it.Label, new Rect(c.X - 50, r.Y - 17, 100, 14), 11, false, B("#e6e6ea"));
            return;
        }
        if (it.Kind == "key")
        {
            bool upper = r.Y < 380;                       // all keys are one mint colour; a held key lights up
            dc.DrawRoundedRectangle(held ? KeyLit : KeyMint, P(B("#2f7a68"), 1.5), r, 14, 14);
            dc.DrawRoundedRectangle(Ink, null, new Rect(c.X - 3, r.Y + 14, 6, upper ? 26 : r.Height - 28), 3, 3);
            if (it.Label.Length > 0) Text(dc, it.Label, new Rect(r.X, r.Bottom - 18, r.Width, 14), 10, true, Ink);
            return;
        }
        dc.DrawRoundedRectangle(held ? KeyLit : KeyMint, P(B("#2f7a68"), 1.5), r, 8, 8);
        Text(dc, it.Label, r, 11, true, Ink, wrap: true);
    }

    private void DrawScreen(DrawingContext dc)
    {
        var box = new Rect(226, 41, 202, 203);
        dc.DrawRoundedRectangle(Black, P(B("#666666"), 2), box, 14, 14);
        bool linked = _dev.SessionId is not null;
        Text(dc, "DCS-FM1", new Rect(box.X + 10, box.Y + 4, 100, 18), 13, true, LimeLight, TextAlignment.Left);
        Text(dc, linked ? "LINK" : "WAITING", new Rect(box.Right - 90, box.Y + 6, 82, 16), 10, false, linked ? Lime : LimeLabel, TextAlignment.Right);
        if (FocusPage() is { } fp) { DrawFocus(dc, box, _dev.Display[fp], linked); return; }
        const double rh = 20;
        for (int r = 0; r < 8; r++)
        {
            double y = box.Y + 26 + r * rh;
            dc.DrawLine(P(B("#0c1606"), 1), new Point(box.X + 8, y + rh - 1), new Point(box.Right - 8, y + rh - 1));
            if (!_dev.Display.TryGetValue(r, out var u) || (u.Flags & 2) != 0) continue;
            bool stale = (u.Flags & 1) != 0 || !linked;
            Text(dc, u.Label.ToUpperInvariant(), new Rect(box.X + 8, y, 100, rh - 2), 9, false, LimeLabel, TextAlignment.Left);
            Text(dc, u.Value.ToUpperInvariant() + (u.Unit.Length > 0 ? " " + u.Unit : ""), new Rect(box.Right - 112, y, 104, rh - 2), 13, true,
                 stale ? LimeDim : Lime, TextAlignment.Right);
        }
    }

    private void DrawFocus(DrawingContext dc, Rect box, DisplayUpdate u, bool linked)
    {
        bool stale = (u.Flags & 1) != 0 || !linked;
        double cx = box.X + box.Width / 2, top = box.Y;
        if (u.Widget == Msg.WKnob)
        {
            DrawKnob(dc, new Point(cx, top + 76), 48, _cur.GetValueOrDefault(u.Page, u.Pos) / 255.0, stale);
            string txt = u.Value.ToUpperInvariant() + (u.Unit.Length == 1 ? u.Unit : "");
            Text(dc, txt, new Rect(box.X, top + 128, box.Width, 34), 30, true, stale ? LimeDim : Lime);
            Text(dc, u.Label.ToUpperInvariant(), new Rect(box.X + 4, top + 162, box.Width - 8, 36), 17, true, LimeLight, wrap: true);
            return;
        }
        bool lit = u.Pos != 0 && !stale;
        var r = new Rect(cx - 70, top + 34, 140, 84);
        dc.DrawRoundedRectangle(lit ? Lime : B("#1d3309"), P(lit ? LimeLight : LimeLabel, 4), r, 18, 18);
        string word = u.Mode == Msg.ModeToggle ? (u.Pos != 0 ? "ON" : "OFF") : (u.Pos != 0 ? "PRESS" : "READY");
        if (stale) word = "----";
        Text(dc, word, r, 34, true, lit ? B("#0a1405") : LimeLabel);
        var tag = new Rect(cx - 44, top + 126, 88, 20);                          // CLICK / TOGGLE pill
        dc.DrawRoundedRectangle(PillBg, P(LimeLabel, 1.5), tag, 10, 10);
        Text(dc, u.Mode == Msg.ModeToggle ? "TOGGLE" : "CLICK", tag, 12, true, LimeLight);
        Text(dc, u.Label.ToUpperInvariant(), new Rect(box.X + 4, top + 154, box.Width - 8, 44), 17, true, Lime, wrap: true);
    }

    /// <summary>Gauge: track and filled arc over 270 degrees (from lower left, clockwise), cap and pointer.</summary>
    private static void DrawKnob(DrawingContext dc, Point c, double r, double frac, bool stale)
    {
        frac = Math.Max(0, Math.Min(1, frac));
        dc.DrawGeometry(null, P(LimeTrack, 9, PenLineCap.Round), Arc(c, r, 270));
        if (frac > 0) dc.DrawGeometry(null, P(stale ? LimeDim : Lime, 9, PenLineCap.Round), Arc(c, r, 270 * frac));
        dc.DrawEllipse(Black, P(PillBg, 1), c, r - 14, r - 14);
        double th = (-135 + 270 * frac) * Math.PI / 180;
        var tip = new Point(c.X + (r - 18) * Math.Sin(th), c.Y - (r - 18) * Math.Cos(th));
        var mid = new Point(c.X + 8 * Math.Sin(th), c.Y - 8 * Math.Cos(th));
        dc.DrawLine(P(stale ? LimeLabel : LimeLight, 5, PenLineCap.Round), mid, tip);
    }

    /// <summary>Arc starting at 225 degrees (lower left, Qt/math angle) sweeping clockwise on screen by <paramref name="sweep"/> degrees.</summary>
    private static Geometry Arc(Point c, double r, double sweep)
    {
        Point At(double deg) => new(c.X + r * Math.Cos(deg * Math.PI / 180), c.Y - r * Math.Sin(deg * Math.PI / 180));
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(At(225), false, false);
            ctx.ArcTo(At(225 - sweep), new Size(r, r), 0, sweep > 180, SweepDirection.Clockwise, true, false);
        }
        g.Freeze();
        return g;
    }
}
