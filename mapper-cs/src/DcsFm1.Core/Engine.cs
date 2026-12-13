using DcsFm1.Core.DcsBios;

namespace DcsFm1.Core;

/// <summary>
/// Mapping engine: RUN/STOP gate, input to DCS-BIOS command, state to display. Port of dcsfm1/engine.py.
/// No command is sent while stopped, before the first export frame, or if it cannot be validated against the
/// catalog; send failures are counted, never reported as success.
/// </summary>
public sealed class MappingEngine
{
    public const int MaxFixedStepsPerEvent = 8;
    public const string StaleText = "----";
    public const byte FlagStale = 1, FlagBlank = 2;
    public const double KnobStep = 0.05;          // virtual knob travel per click when the control has no output
    public const int PercentAbove = 1000;         // outputs with a bigger range are shown as percent

    private readonly Catalog _catalog;
    private readonly Func<byte[], bool> _send;
    private readonly Action<string, DisplayUpdate>? _show;
    private readonly Action<string, int>? _focus;
    private readonly Func<double> _clock;
    private readonly double _potIntervalS;
    private readonly double _ratePerS;
    private readonly int _burst;
    private double _tokens, _tokT;

    private readonly Dictionary<(string, string), double> _potLast = [];
    private readonly Dictionary<(string, string), (Mapping Mp, Control Ctrl, int Value)> _potPending = [];
    private readonly HashSet<(string, string)> _held = [];
    private readonly Dictionary<(string, string), double> _vpos = [];
    private readonly Dictionary<(string, int), int> _lastPos = [];
    private Dictionary<(string, string, int), Mapping> _index = [];
    private readonly Dictionary<(string, string), int> _cycle = [];
    private readonly Dictionary<(string, int), DisplayUpdate> _lastShown = [];
    private readonly Dictionary<(string, string), double> _touched = [];
    private readonly Dictionary<(string, string), string> _baseline = [];
    private readonly HashSet<(string, string)> _changed = [];

    public Profile Profile { get; set; }
    public StateCache? Cache { get; }
    public bool AllowBeforeSync { get; set; }
    public bool Running { get; private set; }
    public HashSet<string> Offline { get; } = [];
    public long Sent { get; private set; }
    public long Rejected { get; private set; }
    public long Blocked { get; private set; }
    public long Throttled { get; private set; }
    public List<string> Log { get; } = [];

    public MappingEngine(Profile profile, Catalog catalog, Func<byte[], bool> send, StateCache? cache = null,
                         Action<string, DisplayUpdate>? show = null, Action<string, int>? focus = null,
                         bool allowBeforeSync = false, Func<double>? clock = null, double potIntervalS = 0.033,
                         double ratePerS = 300.0, int burst = 60)
    {
        Profile = profile; _catalog = catalog; _send = send; Cache = cache; _show = show; _focus = focus;
        AllowBeforeSync = allowBeforeSync;
        _clock = clock ?? (() => Environment.TickCount64 / 1000.0);
        _potIntervalS = potIntervalS; _ratePerS = ratePerS; _burst = burst;
        _tokens = burst; _tokT = _clock();
    }

    // ---- RUN / STOP ---------------------------------------------------------------------------------------------------

    public List<string> Run(ISet<string>? connected = null)
    {
        var errs = MappingRules.Validate(Profile, _catalog, connected);
        if (errs.Count > 0) { Running = false; return errs; }
        _index = [];
        foreach (var d in Profile.Devices)
            foreach (var mp in d.Mappings) _index[(d.DeviceId, mp.InputType, mp.InputId)] = mp;
        _lastShown.Clear(); _baseline.Clear(); _changed.Clear(); _touched.Clear();
        Running = true;
        return [];
    }

    public void Stop() => Running = false;

    /// <summary>Forget what was sent to the screens, so the next refresh draws everything again.</summary>
    public void Repaint() => _lastShown.Clear();

    /// <summary>Offline devices get no input handling and no display traffic (spec 10.1).</summary>
    public void SetOffline(string deviceId, bool offline)
    {
        if (offline) { Offline.Add(deviceId); return; }
        Offline.Remove(deviceId);
        foreach (var k in _lastShown.Keys.Where(k => k.Item1 == deviceId).ToList()) _lastShown.Remove(k);   // repaint on reconnect
    }

    public bool Synced() => AllowBeforeSync || Cache is null || Cache.Decoder.Frames > 0;

    // ---- input -----------------------------------------------------------------------------------------------------------

    /// <summary>Returns the number of datagrams sent for this event.</summary>
    public int OnInput(string deviceId, InputEvent ev)
    {
        if (!Running) { Blocked++; return 0; }
        if (Offline.Contains(deviceId)) { Blocked++; return 0; }
        if (!Synced()) { Blocked++; Note($"{deviceId}: input ignored, DCS-BIOS not synced"); return 0; }
        string? itype = ev.Kind switch { Msg.KindButton => "button", Msg.KindEncoder => "encoder", Msg.KindPot => "pot", _ => null };
        if (!_index.TryGetValue((deviceId, itype ?? "", ev.InputId), out var mp)) return 0;
        var ctrl = _catalog.ById[mp.ControlId];
        _touched[(deviceId, mp.MappingId)] = _clock();
        Track(deviceId, mp, itype!, ev);
        try
        {
            if (itype == "encoder") return Encoder(deviceId, mp, ctrl, ev.Value);
            if (itype == "button")
            {
                var act = ev.Value switch { 1 => mp.Press, 0 => mp.Release, 2 => mp.LongPress, _ => null };
                return act is not null ? Do(deviceId, mp, ctrl, act, 1) : 0;
            }
            return Pot(deviceId, mp, ctrl, ev.Value);
        }
        catch (Exception e) when (e is ResolveException or CommandException)
        {
            Rejected++;
            Note($"{mp.MappingId}: rejected: {e.Message}");
            return 0;
        }
    }

    /// <summary>Token bucket for continuous inputs. Button press/release/long-press never go through it:
    /// dropping a RELEASE could leave a switch stuck.</summary>
    private bool TakeToken()
    {
        double now = _clock();
        _tokens = Math.Min(_burst, _tokens + (now - _tokT) * _ratePerS);
        _tokT = now;
        if (_tokens < 1) { Throttled++; return false; }
        _tokens -= 1;
        return true;
    }

    private void Track(string dev, Mapping mp, string itype, InputEvent ev)
    {
        var key = (dev, mp.MappingId);
        if (itype == "button")
        {
            if (ev.Value == 1)
            {
                _held.Add(key);
                if (mp.Press is { Action: "TOGGLE" }) _vpos[key] = _vpos.GetValueOrDefault(key, 0.0) >= 0.5 ? 0.0 : 1.0;
            }
            else if (ev.Value == 0) _held.Remove(key);
        }
        else if (itype == "encoder" && ev.Value != 0)
        {
            int d = (ev.Value > 0) != mp.Invert ? 1 : -1;
            _vpos[key] = Math.Max(0.0, Math.Min(1.0, _vpos.GetValueOrDefault(key, 0.0) + d * KnobStep * Math.Abs((int)ev.Value)));
        }
        else if (itype == "pot")
        {
            _vpos[key] = Math.Max(0, Math.Min(127, (int)ev.Value)) / 127.0;
        }
        if (_focus is not null && mp.Display.Enabled && !(itype == "button" && ev.Value == 2))
            _focus(dev, mp.Display.Page);
    }

    private int Encoder(string dev, Mapping mp, Control ctrl, int delta)
    {
        if (delta == 0) return 0;
        if (!TakeToken()) return 0;
        bool cw = (delta > 0) != mp.Invert;
        var act = cw ? mp.Clockwise : mp.Counterclockwise;
        return act is not null ? Do(dev, mp, ctrl, act, Math.Abs(delta)) : 0;
    }

    private int Do(string dev, Mapping mp, Control ctrl, ActionDef act, int count)
    {
        if (act.Action == "CYCLE")
        {
            var key = (dev, mp.MappingId);
            int i = (_cycle.GetValueOrDefault(key, -1) + 1) % act.Values.Count;
            _cycle[key] = i;
            return Emit(ctrl, "set_state", (long)act.Values[i]);
        }
        var (iface, arg) = MappingRules.Resolve(ctrl, act, count);
        if (iface == "fixed_step")
        {
            int n = Math.Min(count, MaxFixedStepsPerEvent), sum = 0;
            for (int k = 0; k < n; k++) sum += Emit(ctrl, iface, arg);
            return sum;
        }
        return Emit(ctrl, iface, arg);
    }

    /// <summary>Pots stream values: at most one per interval; the newest waits in a pending slot for FlushPending.</summary>
    private int Pot(string dev, Mapping mp, Control ctrl, int value)
    {
        var key = (dev, mp.MappingId);
        double now = _clock();
        if (now - _potLast.GetValueOrDefault(key, -1e9) < _potIntervalS)
        {
            _potPending[key] = (mp, ctrl, value);
            Throttled++;
            return 0;
        }
        _potPending.Remove(key);
        _potLast[key] = now;
        return SendPot(mp, ctrl, value);
    }

    private int SendPot(Mapping mp, Control ctrl, int value)
    {
        var sm = ctrl.Inputs.First(i => i.Interface == "set_state");
        int v = Math.Max(0, Math.Min(127, value));
        if (mp.Invert) v = 127 - v;
        return Emit(ctrl, "set_state", (long)Math.Round(v / 127.0 * (sm.MaxValue ?? 0)));
    }

    /// <summary>Deliver the latest throttled pot values once their interval elapsed.</summary>
    public int FlushPending()
    {
        if (!Running) { _potPending.Clear(); return 0; }
        double now = _clock();
        int n = 0;
        foreach (var (key, (mp, ctrl, value)) in _potPending.ToList())
        {
            if (Offline.Contains(key.Item1)) { _potPending.Remove(key); }
            else if (now - _potLast.GetValueOrDefault(key, -1e9) >= _potIntervalS)
            {
                _potPending.Remove(key);
                _potLast[key] = now;
                try { n += SendPot(mp, ctrl, value); }
                catch (CommandException e) { Rejected++; Note($"{mp.MappingId}: rejected: {e.Message}"); }
            }
        }
        return n;
    }

    private int Emit(Control ctrl, string iface, object arg)
    {
        byte[] dg = arg is string s ? CommandBuilder.Build(ctrl, iface, s) : CommandBuilder.Build(ctrl, iface, Convert.ToInt64(arg));
        if (_send(dg)) { Sent++; return 1; }
        Note($"{ctrl.Identifier}: send failed");
        return 0;
    }

    // ---- display ----------------------------------------------------------------------------------------------------------

    /// <summary>Send DISPLAY_UPDATE for entries whose content changed. Stale values show as "----" with the stale flag.</summary>
    public int RefreshDisplays()
    {
        if (!(Running && _show is not null)) return 0;
        int n = 0;
        foreach (var dev in Profile.Devices)
        {
            if (Offline.Contains(dev.DeviceId)) continue;
            foreach (var mp in dev.Mappings)
            {
                var cfg = mp.Display;
                if (!cfg.Enabled) continue;
                var ctrl = _catalog.ById[mp.ControlId];
                var (value, flags) = ValueText(ctrl);
                var (widget, pos, mode, unit) = Widget(dev.DeviceId, mp, ctrl);
                if (widget != 0 && (flags & FlagStale) == 0 && ctrl.Outputs.Count > 0 && ctrl.Outputs[0].Type == "integer")
                    (value, unit) = ShownValue(ctrl, mp, value);
                if (!Visible(dev.DeviceId, mp, value)) { value = ""; flags = FlagBlank; }
                var upd = new DisplayUpdate((byte)cfg.Page,
                    cfg.ShowLabel ? (cfg.Label.Length > 0 ? cfg.Label : mp.ControlId) : "",
                    cfg.ShowValue ? value : "",
                    cfg.ShowUnit ? (cfg.Unit.Length > 0 ? cfg.Unit : unit) : "", flags, widget, pos, mode);
                var key = (dev.DeviceId, cfg.Page);
                if (!_lastShown.TryGetValue(key, out var prev) || prev != upd)
                {
                    _lastShown[key] = upd;
                    _show!(dev.DeviceId, upd);
                    n++;
                }
            }
        }
        return n;
    }

    private (int V, int Max)? Raw(Control ctrl)
    {
        if (Cache is null || ctrl.Outputs.Count == 0 || ctrl.Outputs[0].Type != "integer") return null;
        if (Cache.Get(ctrl.Outputs[0]) is not int v) return null;
        int mx = ctrl.Outputs[0].MaxValue;
        return (v, mx != 0 ? mx : 1);
    }

    private (byte Widget, byte Pos, byte Mode, string Unit) Widget(string dev, Mapping mp, Control ctrl)
    {
        var key = (dev, mp.MappingId);
        var cfg = mp.Display;
        if (cfg.Widget == "text") return (Msg.WText, 0, 0, "");
        var raw = Raw(ctrl);
        if (mp.InputType is "encoder" or "pot")
        {
            int pos;
            if (raw is { } r) pos = (int)Math.Round(255.0 * Math.Min(r.V, r.Max) / r.Max);
            else if (ctrl.Outputs.Count > 0 && ctrl.Outputs[0].Type == "integer") pos = _lastPos.GetValueOrDefault((dev, cfg.Page), 0);
            else pos = (int)Math.Round(255 * _vpos.GetValueOrDefault(key, 0.0));
            _lastPos[(dev, cfg.Page)] = pos;
            return (Msg.WKnob, (byte)pos, 0, "");
        }
        bool toggle = mp.Press is { Action: "TOGGLE" };
        bool lit = toggle ? (raw is { } t ? t.V > 0 : _vpos.GetValueOrDefault(key, 0.0) >= 0.5)
                          : _held.Contains(key) || (raw is { } h && h.V > 0);
        return (Msg.WButton, (byte)(lit ? 1 : 0), toggle ? Msg.ModeToggle : Msg.ModeClick, "");
    }

    /// <summary>Pilot-friendly (text, unit): percent for the 0..65535 style ranges.</summary>
    private (string, string) ShownValue(Control ctrl, Mapping mp, string value)
    {
        if (Raw(ctrl) is not { } raw) return (value, "");
        if (mp.InputType == "button") return (raw.V > 0 ? "ON" : "OFF", "");
        if (raw.Max >= PercentAbove) return (((int)Math.Round(100.0 * raw.V / raw.Max)).ToString(), "%");
        return (raw.V.ToString(), "");
    }

    /// <summary>Display modes (spec 9.3): always / on_input (timed) / on_change.</summary>
    private bool Visible(string dev, Mapping mp, string value)
    {
        var cfg = mp.Display;
        var key = (dev, mp.MappingId);
        if (cfg.Mode == "on_input") return _touched.TryGetValue(key, out var t) && _clock() - t <= cfg.HoldS;
        if (cfg.Mode == "on_change")
        {
            if (_changed.Contains(key)) return true;
            if (!_baseline.TryGetValue(key, out var baseVal)) { _baseline[key] = value; baseVal = value; }
            if (value != baseVal && value != StaleText) { _changed.Add(key); return true; }
            return false;
        }
        return true;
    }

    private (string, byte) ValueText(Control ctrl)
    {
        if (Cache is null || ctrl.Outputs.Count == 0) return (StaleText, FlagStale);
        var v = Cache.Get(ctrl.Outputs[0]);
        return v is null ? (StaleText, FlagStale) : (v.ToString() ?? "", (byte)0);
    }

    private void Note(string s)
    {
        Log.Add(s);
        if (Log.Count > 200) Log.RemoveRange(0, Log.Count - 200);
    }
}
