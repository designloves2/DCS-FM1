namespace DcsFm1.Core.Macros;

/// <summary>
/// Binding input strings: "button:3", "button:3:long", "button:3:double", "encoder:20:cw", "pot:30:up", each
/// optionally followed by "@button:N" = only while button N is held (a layer).
/// </summary>
public static class MacroInput
{
    public static (string Base, string Layer) Split(string input)
    {
        int at = input.IndexOf('@');
        return at < 0 ? (input, "") : (input[..at], input[(at + 1)..]);
    }

    /// <summary>Change how a button is pressed ("", "long", "double"); other inputs are returned unchanged.</summary>
    public static string WithPress(string input, string how)
    {
        var (b, layer) = Split(input);
        var p = b.Split(':');
        if (p[0] != "button" || p.Length < 2) return input;
        string s = $"button:{p[1]}" + (how.Length > 0 ? ":" + how : "");
        return layer.Length > 0 ? $"{s}@{layer}" : s;
    }

    // English on purpose: without a screen name this text goes to the FM-1, whose fonts are ASCII only
    private static string Name(string kind, int id) => kind switch
    {
        "button" => id >= 32 ? $"KEY {id - 31}" : $"BTN {id}",
        "encoder" => id switch { 20 => "SELECT", 21 => "ALGO", 22 => "PRESETS", _ => $"KNOB{id - 22}" },
        "pot" => "MASTER",
        _ => $"{kind} {id}",
    };

    public static string Describe(string input)
    {
        var (b, layer) = Split(input);
        var p = b.Split(':');
        if (p.Length < 2 || !int.TryParse(p[1], out int id)) return input;
        string how = p.Length > 2 ? p[2] switch
        {
            "long" => " LONG", "double" => " x2", "cw" => " Right Turn", "ccw" => " Left Turn", "up" => " UP", "down" => " DOWN", _ => " " + p[2],
        } : "";
        var l = layer.Split(':');
        string held = l.Length == 2 && int.TryParse(l[1], out int h) ? $"{Name(l[0], h)}+" : "";
        return held + Name(p[0], id) + how;
    }
}
