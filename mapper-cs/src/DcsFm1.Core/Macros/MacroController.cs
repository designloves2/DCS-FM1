namespace DcsFm1.Core.Macros;

/// <summary>
/// The manual DCS / Macro switch and everything Macro mode needs: the engine, the saved bindings, "learn" for the
/// editor, and the FM-1 screen (binding labels; the one just used is shown big). DCS mode is untouched.
/// </summary>
public sealed class MacroController : IDisposable
{
    private const int Pages = 8;
    private long _volumeUntil, _volumeSent;
    private long _listUntil;              // after scrolling: keep the list up, page 0 goes without a widget
    private int _volume;
    private Timer? _volumeLater;
    /// <summary>Knob 3 is reserved: it scrolls the list on the FM-1 screen and is never a shortcut.</summary>
    public const int ScrollKnob = 22;
    private int _offset;
    private readonly AppController _ctl;
    private readonly object _screen = new();
    private readonly DisplayUpdate[] _pages = new DisplayUpdate[Pages];
    private Action<string>? _learn;
    private long _lastFocus, _lastFired;
    private int _focused = -1;
    private int _layer = -1;              // learn: a button held while something else is operated

    public string? Path { get; }
    public MacroProfile Profile { get; }
    public MacroEngine Engine { get; }
    public bool MacroMode => Profile.MacroMode;
    public event Action? ModeChanged;

    public MacroController(AppController ctl, IInputSender sender, string? path)
    {
        _ctl = ctl;
        Path = path;
        string? problem = null;
        Profile = path is null ? new MacroProfile() : MacroProfile.Load(path, out problem);
        if (problem is not null) ctl.Note(problem);
        Engine = new MacroEngine(sender, Profile) { Fired = OnFired, Log = ctl.Note };
        Apply();
    }

    public void SetMode(bool macro)
    {
        if (Profile.MacroMode == macro) return;
        if (!macro && !_ctl.HasDcsBios) { _ctl.Note("DCS mode needs DCS-BIOS"); return; }
        Profile.MacroMode = macro;
        if (!macro) Engine.ReleaseAll();
        Apply();
        Save();
        _ctl.Note(macro ? "mode: MACRO (DCS paused)" : "mode: DCS");
        ModeChanged?.Invoke();
    }

    /// <summary>The next FM-1 input is reported (as a binding input string) instead of being executed.</summary>
    public void Learn(Action<string>? got)
    {
        _learn = got;
        _layer = -1;
        Apply();
    }

    public void SetForeground(string? app)
    {
        if (app == Engine.ForegroundApp) return;
        Engine.ForegroundApp = app;
        _offset = 0;
        Paint(rebuild: true);
    }

    /// <summary>Take over imported macros (and their DCS / Macro switch).</summary>
    public void Replace(MacroProfile imported)
    {
        Engine.ReleaseAll();
        Profile.Apps = imported.Apps;
        SetMode(imported.MacroMode);
        Save();
        Paint(rebuild: true);
    }

    public void Save()
    {
        if (Path is null) return;
        try { Profile.Save(Path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _ctl.Note($"macros not saved: {e.Message}"); }
    }

    private void Apply()
    {
        bool take = Profile.MacroMode || _learn is not null;
        _ctl.Runtime.SetIntercept(take ? OnInput : null);
        if (Profile.MacroMode) Paint(rebuild: true);
    }

    private void OnInput(string uid, InputEvent ev)
    {
        if (ev.Kind == Msg.KindEncoder && ev.InputId == ScrollKnob)
        {
            if (_learn is null && Profile.MacroMode) Scroll(Math.Sign(ev.Value));
            return;
        }
        if (_learn is { } got)
        {
            if (ev.Kind == Msg.KindButton && ev.Value == 1 && _layer < 0) { _layer = ev.InputId; return; }   // wait: tap or layer?
            string? input = ev.Kind switch
            {
                Msg.KindButton when ev.Value == 0 && ev.InputId == _layer => $"button:{ev.InputId}",
                Msg.KindButton when ev.Value == 1 => $"button:{ev.InputId}@button:{_layer}",
                Msg.KindEncoder => $"encoder:{ev.InputId}:{(ev.Value > 0 ? "cw" : "ccw")}",
                _ => null,
            };
            if (input is null) return;
            if (ev.Kind == Msg.KindEncoder && _layer >= 0) input += $"@button:{_layer}";
            _layer = -1;
            _learn = null;
            Apply();
            got(input);
        }
        else if (Profile.MacroMode)
        {
            Engine.OnInput(ev);
            if (ev.Kind == Msg.KindPot) ShowVolume(((ev.Value & 0xFF) * 100 + 63) / 127);
        }
    }

    /// <summary>Send the Macro screen. Called on mode/app changes and once a second (an FM-1 may just have connected).</summary>
    public void Paint(bool rebuild = false)
    {
        if (!Profile.MacroMode) return;
        // redrawing the FM-1 screen while a knob is turning slows the unit: skip the periodic refresh then
        if (!rebuild && Environment.TickCount64 - _lastFired < 2000) return;
        if (!rebuild && Environment.TickCount64 < _volumeUntil) return;   // the volume knob is on screen
        lock (_screen)
        {
            if (rebuild)
            {
                string? app = Engine.ForegroundApp;
                var list = Listed().Skip(_offset).Take(Pages).ToList();
                for (int i = 0; i < Pages; i++)
                    _pages[i] = i < list.Count ? Screen((byte)i, list[i]) : new DisplayUpdate((byte)i, i == 0 ? "MACRO" : "", "", "");
            }
            foreach (var uid in _ctl.Runtime.ConnectedUids())
                foreach (var p in _pages)
                    if (p is not null)
                        _ctl.Runtime.Show(uid, p.Page == 0 && Environment.TickCount64 < _listUntil ? p with { Widget = 0 } : p);
        }
    }

    /// <summary>Big volume knob on the FM-1. At most one redraw per 80 ms; the last position is always sent.</summary>
    private void ShowVolume(int percent)
    {
        lock (_screen)
        {
            _volume = percent;
            _volumeUntil = Environment.TickCount64 + 3500;      // the big view stays 3 s
            long wait = _volumeSent + 80 - Environment.TickCount64;
            if (wait <= 0) SendVolume();
            else
            {
                _volumeLater ??= new Timer(_ => { lock (_screen) if (Profile.MacroMode) SendVolume(); });
                _volumeLater.Change(wait, Timeout.Infinite);
            }
        }
    }

    private void SendVolume()
    {
        _volumeSent = Environment.TickCount64;
        _focused = -1;                                          // the next macro redraws the big view
        var page = new DisplayUpdate(Pages - 1, "VOLUME", _volume.ToString(), "%", Flags: Msg.FlagMacro, Widget: 1, Pos: (byte)(_volume * 255 / 100));
        foreach (var uid in _ctl.Runtime.ConnectedUids())
        {
            _ctl.Runtime.Show(uid, page);
            _ctl.Runtime.Focus(uid, Pages - 1);
        }
    }

    private List<MacroBinding> Listed() =>
        Profile.For(Engine.ForegroundApp ?? "*")?.Bindings.Where(b => b.Action.Trim().Length > 0).ToList() ?? [];

    /// <summary>Move the FM-1 list by one line and show the list (not the big view).</summary>
    private void Scroll(int step)
    {
        lock (_screen)
        {
            _offset = Math.Clamp(_offset + step, 0, Math.Max(0, Listed().Count - Pages));
            _lastFired = 0; _focused = -1;
            _listUntil = Environment.TickCount64 + 3500;   // longer than the big view lasts on the FM-1
            Paint(rebuild: true);
            // a page without a widget cannot be shown big: focusing it brings the list back
            var plain = _pages[0] with { Widget = 0 };
            foreach (var uid in _ctl.Runtime.ConnectedUids())
            {
                _ctl.Runtime.Show(uid, plain);
                _ctl.Runtime.Focus(uid, 0);
            }
        }
    }

    private static DisplayUpdate Screen(byte page, MacroBinding b) =>
        new(page, (b.Label.Length > 0 ? b.Label : MacroInput.Describe(b.Input)).ToUpperInvariant(), b.Action.All(char.IsAscii) ? b.Action.ToUpperInvariant() : "TEXT", "", Flags: Msg.FlagMacro,
            Widget: (byte)(b.Input.StartsWith("button") ? 2 : 1), Pos: 128);

    private void OnFired(MacroBinding b)
    {
        lock (_screen)
        {
            int page = Array.FindIndex(_pages, p => p is not null && p.Label == Screen(0, b).Label);
            if (page < 0) page = Pages - 1;
            var next = Screen((byte)page, b);
            long now = Environment.TickCount64;
            _lastFired = now;
            _listUntil = 0;
            // same thing shown big a moment ago: nothing to redraw
            if (page == _focused && next.Equals(_pages[page]) && now - _lastFocus < 1000) return;
            _focused = page; _lastFocus = now;
            _pages[page] = next;
            foreach (var uid in _ctl.Runtime.ConnectedUids())
            {
                _ctl.Runtime.Show(uid, _pages[page]);
                _ctl.Runtime.Focus(uid, page);
            }
        }
    }

    public void Dispose()
    {
        _ctl.Runtime.SetIntercept(null);
        _volumeLater?.Dispose();
        Engine.Dispose();
    }
}
