namespace DcsFm1.Core.Macros;

/// <summary>
/// Turns real key and mouse events into the macro text. Modifiers join the key or click that follows them; a
/// modifier pressed and released on its own is recorded by itself; key auto-repeat is ignored.
/// </summary>
public sealed class MacroRecorder
{
    private readonly List<string> _steps = [];
    private readonly List<int> _mods = [];
    private readonly HashSet<int> _down = [];
    private readonly HashSet<int> _usedMods = [];
    private long _last = -1;

    public bool RecordWaits { get; set; } = true;
    public bool RecordPositions { get; set; }
    public int Count => _steps.Count;
    public string Text => string.Join(", ", _steps);

    public static bool IsModifier(int vk) => vk is >= 0xA0 and <= 0xA5 or 0x5B or 0x5C or >= 0x10 and <= 0x12;

    public void Key(int vk, bool down, long ms)
    {
        if (down)
        {
            if (!_down.Add(vk)) return;                     // auto-repeat
            if (IsModifier(vk)) _mods.Add(vk);
            else Add(MacroSyntax.NameOf(vk), ms);
        }
        else
        {
            _down.Remove(vk);
            if (_mods.Contains(vk) && !_usedMods.Contains(vk)) Add(null, ms);
            _mods.Remove(vk);
            _usedMods.Remove(vk);
        }
    }

    public void Click(int button, int x, int y, long ms)
    {
        if (RecordPositions) { Wait(ms); _steps.Add($"moveto {x} {y}"); _last = ms; }
        Add(button switch { 1 => "rclick", 2 => "mclick", 3 => "back", 4 => "forward", _ => "click" }, ms);
    }

    public void Wheel(bool up, long ms) => Add(up ? "scroll_up" : "scroll_down", ms);

    public void Tilt(bool right, long ms) => Add(right ? "scroll_right" : "scroll_left", ms);

    public bool ModifierHeld => _mods.Count > 0;

    private void Wait(long ms)
    {
        if (RecordWaits && _last >= 0 && ms - _last >= 300)
            _steps.Add($"wait {Math.Min(10000, (ms - _last + 50) / 100 * 100)}");
    }

    private void Add(string? what, long ms)
    {
        Wait(ms);
        var parts = _mods.Select(MacroSyntax.NameOf).ToList();
        if (what is not null) parts.Add(what);
        foreach (var m in _mods) _usedMods.Add(m);
        _steps.Add(string.Join('+', parts));
        _last = ms;
    }
}
