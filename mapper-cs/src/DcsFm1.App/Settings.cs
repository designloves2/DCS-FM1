using System.IO;
using System.Text.Json;

namespace DcsFm1.App;

/// <summary>Per-user settings: the paths the Firmware window remembers (%APPDATA%\DCS-FM1\settings.json).</summary>
public sealed class Settings
{
    public string MFlasherExe { get; set; } = "";
    public string DcsPackage { get; set; } = "";
    public string StockPackage { get; set; } = "";
    public string BackupDir { get; set; } = DefaultBackupDir();

    public static string FilePath => Path.Combine(
        Environment.GetEnvironmentVariable("APPDATA") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "DCS-FM1", "settings.json");

    public static string DefaultBackupDir() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "DCS-FM1", "backups");

    public static Settings Load()
    {
        var s = new Settings();
        try { s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? s; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { /* first run: defaults */ }
        if (s.DcsPackage.Length == 0)
        {
            const string guess = @"C:\AI\fm1-firmware\fm1-base\dcs_fm1\build\dcsfm1.fwsc";
            if (File.Exists(guess)) s.DcsPackage = guess;
        }
        if (s.BackupDir.Length == 0) s.BackupDir = DefaultBackupDir();
        const string made = @"C:\AI\fm1-firmware\backups";          // backups made before the Mapper had this window
        if (s.BackupDir == DefaultBackupDir() && !Directory.Exists(s.BackupDir) && Directory.Exists(made)) s.BackupDir = made;
        return s;
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}
