using System.Text.Json;
using System.Text.RegularExpressions;

namespace DcsFm1.Core.DcsBios;

public sealed record InputSpec(string Interface, string Description = "", int? MaxValue = null,
                               int? SuggestedStep = null, string? Argument = null);

public sealed record OutputSpec(int Address, int Mask, int ShiftBy, int MaxValue, string Type,
                                int? MaxLength = null, string Description = "");

public sealed class Control
{
    public string Identifier { get; init; } = "";
    public string Category { get; init; } = "";
    public string ControlType { get; init; } = "";
    public string Description { get; init; } = "";
    public List<InputSpec> Inputs { get; init; } = [];
    public List<OutputSpec> Outputs { get; init; } = [];
    public bool HasInput => Inputs.Count > 0;
    public bool HasOutput => Outputs.Count > 0;
}

/// <summary>DCS-BIOS control catalog (doc/json/&lt;module&gt;.json) and its word search. Port of dcsbios/catalog.py.</summary>
public sealed class Catalog
{
    public string Module { get; }
    public List<Control> Controls { get; } = [];          // file order
    public Dictionary<string, Control> ById { get; } = [];
    public List<string> Errors { get; } = [];

    public Catalog(string module) => Module = module;

    public void Add(Control c)
    {
        if (ById.TryGetValue(c.Identifier, out var old)) Controls.Remove(old);   // later duplicate replaces, like a dict
        ById[c.Identifier] = c;
        Controls.Add(c);
    }

    /// <summary>DCS_BIOS_DIR, else the Saved Games folder DCS uses ("DCS", or "DCS.openbeta" on older installs).</summary>
    public static string DefaultDir
    {
        get
        {
            if (Environment.GetEnvironmentVariable("DCS_BIOS_DIR") is { Length: > 0 } set) return set;
            string saved = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Saved Games");
            string stable = Path.Combine(saved, "DCS", "Scripts", "DCS-BIOS");
            string beta = Path.Combine(saved, "DCS.openbeta", "Scripts", "DCS-BIOS");
            return !Directory.Exists(stable) && Directory.Exists(beta) ? beta : stable;
        }
    }

    public static string JsonDir(string? dcsBiosDir = null) => Path.Combine(dcsBiosDir ?? DefaultDir, "doc", "json");

    public static IReadOnlyList<string> ListModules(string? dcsBiosDir = null)
    {
        string d = JsonDir(dcsBiosDir);
        if (!Directory.Exists(d)) return [];
        var skip = new HashSet<string> { "AircraftAliases", "CommonData" };
        return Directory.EnumerateFiles(d, "*.json").Select(f => Path.GetFileNameWithoutExtension(f))
            .Where(n => !skip.Contains(n)).OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    public static Catalog LoadModule(string module, string? dcsBiosDir = null) =>
        Load(Path.Combine(JsonDir(dcsBiosDir), module + ".json"), module);

    public static Catalog Load(string path, string? module = null)
    {
        var cat = new Catalog(module ?? Path.GetFileNameWithoutExtension(path));
        JsonDocument doc;
        try { doc = JsonDocument.Parse(File.ReadAllText(path)); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            cat.Errors.Add($"{path}: {e.Message}");
            return cat;
        }
        using (doc)
        {
            foreach (var catProp in doc.RootElement.EnumerateObject())
            {
                if (catProp.Value.ValueKind != JsonValueKind.Object)
                {
                    cat.Errors.Add($"{path}: category '{catProp.Name}' is not an object");
                    continue;
                }
                foreach (var item in catProp.Value.EnumerateObject())
                {
                    try { cat.Add(Parse(catProp.Name, item.Name, item.Value)); }
                    catch (Exception e) when (e is InvalidOperationException or KeyNotFoundException or FormatException)
                    {
                        cat.Errors.Add($"{catProp.Name}/{item.Name}: {e.Message}");
                    }
                }
            }
        }
        return cat;
    }

    private static string Str(JsonElement e, string name, string dflt) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : dflt;

    private static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    private static Control Parse(string category, string ident, JsonElement raw)
    {
        var c = new Control
        {
            Identifier = Str(raw, "identifier", ident),
            Category = Str(raw, "category", category),
            ControlType = Str(raw, "control_type", ""),
            Description = Str(raw, "description", ""),
        };
        if (raw.TryGetProperty("inputs", out var ins) && ins.ValueKind == JsonValueKind.Array)
            foreach (var i in ins.EnumerateArray())
                c.Inputs.Add(new InputSpec(Str(i, "interface", ""), Str(i, "description", ""), Int(i, "max_value"),
                                           Int(i, "suggested_step"), i.TryGetProperty("argument", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null));
        if (raw.TryGetProperty("outputs", out var outs) && outs.ValueKind == JsonValueKind.Array)
            foreach (var o in outs.EnumerateArray())
            {
                if (!o.TryGetProperty("address", out var addr)) continue;
                c.Outputs.Add(new OutputSpec(addr.GetInt32(), Int(o, "mask") ?? 0, Int(o, "shift_by") ?? 0, Int(o, "max_value") ?? 0,
                                             Str(o, "type", "integer"), Int(o, "max_length"), Str(o, "description", "")));
            }
        return c;
    }

    // ---- search (word based; tiers, first non-empty wins) -------------------------------------------------------------

    private static string Norm(string s) => s.ToLowerInvariant().Replace('_', ' ');

    private static bool Like(string w, string tok) =>
        tok.Contains(w, StringComparison.Ordinal) ||
        (w.Length >= 3 && Math.Abs(w.Length - tok.Length) <= 1 && TextSim.Ratio(w, tok) >= 0.66);

    /// <summary>
    /// '_' and spaces separate words; case and word order are ignored. Tiers, first non-empty wins:
    /// 1 every word is in the identifier; 2 same, tolerating small typos; 3 every word is in
    /// identifier/description/category; 4 same with typos.
    /// </summary>
    public List<Control> Search(string text)
    {
        var words = Regex.Split(text.ToLowerInvariant(), @"[\s_]+").Where(w => w.Length > 0).ToList();
        if (words.Count == 0) return [.. Controls];

        static List<string> IdentToks(Control c) => [.. c.Identifier.ToLowerInvariant().Split('_')];
        static List<string> AllToks(Control c)
        {
            var t = IdentToks(c);
            t.AddRange(Regex.Split($"{c.Description} {c.Category}".ToLowerInvariant(), @"\W+").Where(x => x.Length > 0));
            return t;
        }

        Func<Control, bool>[] tiers =
        [
            c => words.All(w => Norm(c.Identifier).Contains(w, StringComparison.Ordinal)),
            c => { var t = IdentToks(c); return words.All(w => t.Any(x => Like(w, x))); },
            c => words.All(w => Norm($"{c.Identifier} {c.Description} {c.Category}").Contains(w, StringComparison.Ordinal)),
            c => { var t = AllToks(c); return words.All(w => t.Any(x => x.Length > 0 && Like(w, x))); },
        ];
        foreach (var ok in tiers)
        {
            var hits = Controls.Where(ok).ToList();
            if (hits.Count > 0)
            {
                hits.Sort((a, b) => string.CompareOrdinal(a.Identifier, b.Identifier));
                return hits;
            }
        }
        return [];
    }
}
