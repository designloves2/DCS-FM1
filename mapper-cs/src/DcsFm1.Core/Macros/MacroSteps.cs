using System.Globalization;

namespace DcsFm1.Core.Macros;

public enum StepKind { KeyDown, KeyUp, MouseDown, MouseUp, Wheel, HWheel, Move, Wait, Text, MoveTo, Lock, Open, Brightness, Volume }

/// <summary>One low-level action. <see cref="Code"/> is a Windows virtual key or a mouse button (0 left, 1 right, 2 middle, 3 back, 4 forward).</summary>
public readonly record struct Step(StepKind Kind, int Code = 0, int X = 0, int Y = 0, string Text = "");

/// <summary>A parsed macro. Hold macros keep their keys down while the FM-1 button is held.</summary>
public sealed record Macro(IReadOnlyList<Step> Press, IReadOnlyList<Step> Release, bool Hold);

/// <summary>
/// The macro text the user types, comma separated:
///   ctrl+shift+s            a key chord            ctrl+click, alt+scroll_up     keys + mouse action
///   click rclick mclick dblclick scroll_up scroll_down scroll_left scroll_right
///   move 10 -5              relative mouse move    wait 100                      milliseconds
///   text Hello, world       types the rest of the line (keep it last)
///   hold shift              (alone) keys stay down while the FM-1 button is held
///   ctrl+z x3               repeat                 down shift / up shift         press or let go on its own
///   drag 100 0              left-button drag       back forward                  mouse side buttons
///   open C:\a.exe | https://…   opens a program, file or address (rest of the line)
/// </summary>
public static class MacroSyntax
{
    private static readonly Dictionary<string, int> Keys = BuildKeys();

    private static Dictionary<string, int> BuildKeys()
    {
        var k = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["ctrl"] = 0xA2, ["shift"] = 0xA0, ["alt"] = 0xA4, ["win"] = 0x5B, ["rctrl"] = 0xA3, ["rshift"] = 0xA1, ["ralt"] = 0xA5,
            ["enter"] = 0x0D, ["esc"] = 0x1B, ["tab"] = 0x09, ["space"] = 0x20, ["backspace"] = 0x08, ["delete"] = 0x2E, ["del"] = 0x2E,
            ["insert"] = 0x2D, ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pagedown"] = 0x22,
            ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28, ["printscreen"] = 0x2C, ["capslock"] = 0x14,
            [";"] = 0xBA, ["="] = 0xBB, ["plus"] = 0xBB, ["comma"] = 0xBC, ["-"] = 0xBD, ["minus"] = 0xBD, ["."] = 0xBE,
            ["/"] = 0xBF, ["`"] = 0xC0, ["["] = 0xDB, ["\\"] = 0xDC, ["]"] = 0xDD, ["'"] = 0xDE,
            ["hangul"] = 0x15, ["hanja"] = 0x19, ["apps"] = 0x5D, ["pause"] = 0x13, ["numlock"] = 0x90, ["scrolllock"] = 0x91, ["rwin"] = 0x5C,
            ["nummul"] = 0x6A, ["numadd"] = 0x6B, ["numsub"] = 0x6D, ["numdec"] = 0x6E, ["numdiv"] = 0x6F,
            ["mediastop"] = 0xB2, ["browserback"] = 0xA6, ["browserforward"] = 0xA7, ["refresh"] = 0xA8, ["volup"] = 0xAF, ["voldown"] = 0xAE, ["mute"] = 0xAD, ["playpause"] = 0xB3, ["nexttrack"] = 0xB0, ["prevtrack"] = 0xB1,
        };
        for (char c = 'a'; c <= 'z'; c++) k[c.ToString()] = 0x41 + (c - 'a');
        for (char c = '0'; c <= '9'; c++) { k[c.ToString()] = 0x30 + (c - '0'); k["num" + c] = 0x60 + (c - '0'); }
        for (int i = 1; i <= 24; i++) k["f" + i] = 0x6F + i;
        return k;
    }

    /// <summary>The word for a virtual key (vkNNN for keys without one): what the recorder writes.</summary>
    public static string NameOf(int vk)
    {
        foreach (var (name, code) in Keys)
            if (code == vk && name is not ("del" or "plus" or "minus")) return name;
        return "vk" + vk.ToString(CultureInfo.InvariantCulture);
    }

    private static bool TryKey(string t, out int vk) =>
        Keys.TryGetValue(t, out vk) || (t.StartsWith("vk") && int.TryParse(t[2..], out vk) && vk is > 0 and < 256);

    public static bool TryParse(string? text, out Macro macro, out string error)
    {
        macro = new Macro([], [], false);
        error = "";
        var press = new List<Step>();
        var release = new List<Step>();
        bool hold = false;
        string rest = (text ?? "").Trim();
        while (rest.Length > 0)
        {
            string part;
            if (rest.StartsWith("open ", StringComparison.OrdinalIgnoreCase)) { press.Add(new Step(StepKind.Open, Text: rest[5..].Trim().Trim('"'))); break; }
            if (rest.StartsWith("text ", StringComparison.OrdinalIgnoreCase)) { press.Add(new Step(StepKind.Text, Text: rest[5..])); break; }
            int comma = rest.IndexOf(',');
            if (comma < 0) { part = rest.Trim(); rest = ""; }
            else { part = rest[..comma].Trim(); rest = rest[(comma + 1)..].Trim(); }
            if (part.Length == 0) continue;
            var words = part.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string head = words[0].ToLowerInvariant();
            if (head is "down" or "up" && words.Length == 2)
            {
                var d = new List<Step>(); var u = new List<Step>();
                if (!Chord(words[1], d, u, out error, holdOnly: true)) return false;
                press.AddRange(head == "down" ? d : u);
                continue;
            }
            if (head == "drag")
            {
                if (words.Length != 3 || !int.TryParse(words[1], out int x) || !int.TryParse(words[2], out int y))
                { error = "drag needs two numbers, for example: drag 100 0"; return false; }
                press.AddRange([new Step(StepKind.MouseDown), new Step(StepKind.Wait, X: 30), new Step(StepKind.Move, X: x, Y: y), new Step(StepKind.Wait, X: 30), new Step(StepKind.MouseUp)]);
                continue;
            }
            int times = 1;
            if (words.Length == 2 && words[1].Length > 1 && words[1][0] is 'x' or 'X' && int.TryParse(words[1][1..], out int n) && n is > 0 and <= 100)
            { times = n; words = [words[0]]; part = words[0]; }
            if (head is "brightness_up" or "brightness_down" && words.Length == 1) { press.Add(new Step(StepKind.Brightness, X: head == "brightness_up" ? 10 : -10)); continue; }
            if (head == "lock" && words.Length == 1) { press.Add(new Step(StepKind.Lock)); continue; }
            if (head == "wait")
            {
                if (words.Length != 2 || !int.TryParse(words[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ms) || ms < 0 || ms > 10000)
                { error = "wait needs 0..10000 milliseconds"; return false; }
                press.Add(new Step(StepKind.Wait, X: ms));
            }
            else if (head == "move")
            {
                if (words.Length != 3 || !int.TryParse(words[1], out int dx) || !int.TryParse(words[2], out int dy))
                { error = "move needs two numbers, for example: move 10 -5"; return false; }
                press.Add(new Step(StepKind.Move, X: dx, Y: dy));
            }
            else if (head == "moveto")
            {
                if (words.Length != 3 || !int.TryParse(words[1], out int x) || !int.TryParse(words[2], out int y))
                { error = "moveto needs a screen position, for example: moveto 960 540"; return false; }
                press.Add(new Step(StepKind.MoveTo, X: x, Y: y));
            }
            else if (head == "hold")
            {
                if (words.Length != 2 || press.Count > 0 || rest.Length > 0) { error = "hold must be the only step, for example: hold shift"; return false; }
                if (!Chord(words[1], press, release, out error, holdOnly: true)) return false;
                hold = true;
            }
            else
            {
                if (words.Length != 1) { error = $"unknown step: {part}"; return false; }
                var up = new List<Step>();
                if (!Chord(part, press, up, out error, holdOnly: false)) return false;
                press.AddRange(up);
                if (times > 1)
                {
                    var once = new List<Step>(); var back = new List<Step>();
                    Chord(part, once, back, out _, holdOnly: false);
                    for (int i = 1; i < times; i++) { press.AddRange(once); press.AddRange(back); }
                }
            }
        }
        if (press.Count == 0) { error = "empty macro"; return false; }
        macro = new Macro(press, release, hold);
        return true;
    }

    /// <summary>"ctrl+shift+s": downs go to <paramref name="down"/>, ups (reverse order) to <paramref name="up"/>.</summary>
    private static bool Chord(string chord, List<Step> down, List<Step> up, out string error, bool holdOnly)
    {
        error = "";
        var ups = new List<Step>();
        var tokens = chord.Split('+', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) { error = "empty step (use the word plus for the + key)"; return false; }
        foreach (var raw in tokens)
        {
            string t = raw.Trim().ToLowerInvariant();
            int button = t switch { "click" or "lclick" => 0, "rclick" => 1, "mclick" => 2, "back" => 3, "forward" => 4, _ => -1 };
            if (TryKey(t, out int vk)) { down.Add(new Step(StepKind.KeyDown, vk)); ups.Add(new Step(StepKind.KeyUp, vk)); }
            else if (button >= 0) { down.Add(new Step(StepKind.MouseDown, button)); ups.Add(new Step(StepKind.MouseUp, button)); }
            else if (holdOnly) { error = $"cannot hold: {raw}"; return false; }
            else if (t == "dblclick")
                down.AddRange([new Step(StepKind.MouseDown), new Step(StepKind.MouseUp), new Step(StepKind.MouseDown), new Step(StepKind.MouseUp)]);
            else if (t is "scroll_up" or "scroll_down") down.Add(new Step(StepKind.Wheel, Y: t == "scroll_up" ? 1 : -1));
            else if (t is "scroll_left" or "scroll_right") down.Add(new Step(StepKind.HWheel, X: t == "scroll_right" ? 1 : -1));
            else { error = $"unknown key: {raw}"; return false; }
        }
        ups.Reverse();
        up.AddRange(ups);
        return true;
    }
}
