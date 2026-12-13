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

    private static string Name(string kind, int id) => kind switch
    {
        "button" => id >= 32 ? $"건반 {id - 31}" : $"버튼 {id}",
        "encoder" => id switch { 20 => "SELECT 노브", 21 => "ALGORITHM 노브", 22 => "PRESETS 노브", _ => $"KNOB{id - 22}" },
        "pot" => "MASTER 노브",
        _ => $"{kind} {id}",
    };

    public static string Describe(string input)
    {
        var (b, layer) = Split(input);
        var p = b.Split(':');
        if (p.Length < 2 || !int.TryParse(p[1], out int id)) return input;
        string how = p.Length > 2 ? p[2] switch
        {
            "long" => " · 길게", "double" => " · 두 번", "cw" => " · 오른쪽", "ccw" => " · 왼쪽", "up" => " · 올림", "down" => " · 내림", _ => " · " + p[2],
        } : "";
        var l = layer.Split(':');
        string held = l.Length == 2 && int.TryParse(l[1], out int h) ? $"{Name(l[0], h)} 누른 채 + " : "";
        return held + Name(p[0], id) + how;
    }
}
