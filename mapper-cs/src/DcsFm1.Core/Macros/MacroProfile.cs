using System.Text.Json;

namespace DcsFm1.Core.Macros;

/// <summary>One FM-1 input → one macro. Input: "button:3", "button:3:long", "encoder:20:cw", "encoder:20:ccw", "pot:30:up", "pot:30:down".</summary>
public sealed class MacroBinding
{
    /// <summary>Knobs only: how many times the action runs per notch.</summary>
    public int Repeat { get; set; } = 1;

    public string Input { get; set; } = "";
    public string Label { get; set; } = "";
    public string Action { get; set; } = "";
}

/// <summary>Bindings used while <see cref="Process"/> (exe name without ".exe"; "*" = every other app) is in front.</summary>
public sealed class AppMacros
{
    public string Process { get; set; } = "*";
    public List<MacroBinding> Bindings { get; set; } = [];
}

public sealed class MacroProfile
{
    /// <summary>The manual DCS / Macro switch. False: the FM-1 drives DCS.</summary>
    public bool MacroMode { get; set; }
    public List<AppMacros> Apps { get; set; } = [new AppMacros()];

    public AppMacros? For(string? process) =>
        Apps.FirstOrDefault(a => process is not null && a.Process.Equals(process, StringComparison.OrdinalIgnoreCase))
        ?? Apps.FirstOrDefault(a => a.Process == "*");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>A missing or damaged file gives an empty profile; a damaged one is kept aside, never overwritten.</summary>
    public static MacroProfile Load(string path, out string? problem)
    {
        problem = null;
        if (!File.Exists(path)) return new MacroProfile();
        try { return JsonSerializer.Deserialize<MacroProfile>(File.ReadAllText(path)) ?? new MacroProfile(); }
        catch (Exception e) when (e is JsonException or IOException)
        {
            problem = $"macro file unreadable ({e.Message}); kept as {path}.bad";
            try { File.Copy(path, path + ".bad", overwrite: true); } catch (IOException) { }
            return new MacroProfile();
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path + ".tmp", ToJson());
        File.Move(path + ".tmp", path, overwrite: true);
    }
}
