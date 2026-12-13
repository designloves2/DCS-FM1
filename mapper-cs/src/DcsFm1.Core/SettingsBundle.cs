using System.Text.Json;
using DcsFm1.Core.Macros;

namespace DcsFm1.Core;

/// <summary>Everything the user set up (DCS mappings and macros) in one file, to carry to another PC.</summary>
public sealed class SettingsBundle
{
    public const string Kind = "dcs-fm1-settings";
    public string Format { get; set; } = "";
    public string Saved { get; set; } = "";
    public JsonElement Dcs { get; set; }
    public MacroProfile? Macros { get; set; }

    public static void Export(AppController ctl, MacroController macros, string path)
    {
        var bundle = new SettingsBundle
        {
            Format = Kind, Saved = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
            Dcs = JsonDocument.Parse(ctl.Profile.ToJson()).RootElement, Macros = macros.Profile,
        };
        File.WriteAllText(path, JsonSerializer.Serialize(bundle, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Replace the current settings. Both parts are read completely before anything changes.</summary>
    public static void Import(AppController ctl, MacroController macros, string path)
    {
        var bundle = JsonSerializer.Deserialize<SettingsBundle>(File.ReadAllText(path));
        if (bundle is not { Format: Kind, Macros.Apps: not null } || bundle.Dcs.ValueKind != JsonValueKind.Object
            || bundle.Macros.Apps.Any(a => a?.Bindings is null))
            throw new FormatException("DCS-FM1 설정 파일이 아닙니다.");
        ctl.LoadProfileJson(bundle.Dcs.GetRawText());
        macros.Replace(bundle.Macros);
    }
}
