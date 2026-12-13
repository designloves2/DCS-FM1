using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DcsFm1.Core.Flash;

public sealed class FirmwareException(string message) : Exception(message);

public sealed record BackupRecord(string BinPath, string Sha256, string UnitId, string Firmware, string Flash, string Saved);

/// <summary>
/// Firmware switching with safety rules: backup, install DCS, restore backup, restore stock. The USB work is
/// M-Flasher's. The rules (spec 3.2): never change a unit that has no verified backup of what it runs *now*
/// (stock, SLOOP or any other custom firmware), keep backups per unit, verify them. Port of firmware_manager.py.
/// </summary>
public sealed class FirmwareManager
{
    public const int FlashSize = 1 << 20;
    public const string HintNoUnit =
        "No FM-1 found. Connect it with a USB data cable. If it runs custom firmware (Felucca, SLOOP, Snoop37) hold OCT- and OCT+ for 5 s " +
        "to enter download mode; with m-bootloader hold REC while switching it on.";

    private readonly MFlasher _mf;
    private readonly Action<string> _log;
    private readonly Func<string, bool> _confirm;
    public string BackupDir { get; }

    public FirmwareManager(MFlasher mf, string backupDir, Action<string>? log = null, Func<string, bool>? confirm = null)
    {
        _mf = mf; BackupDir = backupDir; _log = log ?? (_ => { }); _confirm = confirm ?? (_ => false);
        mf.BackupDir = backupDir;
    }

    // ---- unit ------------------------------------------------------------------------------------------------------

    public void EnsureDownloadMode()
    {
        var units = _mf.Find();
        if (units.Any(u => u.Kind == "download")) return;
        if (units.Any(u => u.Kind == "midi"))
        {
            _log("Switching the unit to download mode over USB MIDI...");
            _mf.DownloadMode();
            return;
        }
        throw new FirmwareException(HintNoUnit);
    }

    public UnitInfo Inspect()
    {
        EnsureDownloadMode();
        return _mf.Info();
    }

    // ---- backups ---------------------------------------------------------------------------------------------------

    private static string Sha(string path)
    {
        using var f = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(f)).ToLowerInvariant();
    }

    /// <summary>A backup M-Flasher wrote (.bin + .json), re-verified now: size and SHA-256 must match.</summary>
    public static BackupRecord LoadRecord(string binPath)
    {
        string jp = Path.ChangeExtension(binPath, ".json");
        if (!File.Exists(binPath) || !File.Exists(jp))
            throw new FirmwareException($"backup incomplete (need {Path.GetFileName(binPath)} and its .json)");
        JsonElement meta;
        try { meta = JsonDocument.Parse(File.ReadAllText(jp)).RootElement; }
        catch (Exception e) when (e is IOException or JsonException) { throw new FirmwareException($"backup description unreadable: {e.Message}"); }
        long size = new FileInfo(binPath).Length;
        if (size != FlashSize) throw new FirmwareException($"backup is {size} bytes, expected {FlashSize}");
        string sha = Sha(binPath);
        string S(string k) => meta.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        if (S("sha256").Length > 0 && S("sha256") != sha) throw new FirmwareException("backup image is damaged (SHA-256 does not match its description)");
        return new BackupRecord(binPath, sha, S("unit id"), S("firmware"), S("flash"), S("saved"));
    }

    public List<BackupRecord> Backups(string? unitId = null)
    {
        var res = new List<BackupRecord>();
        if (!Directory.Exists(BackupDir)) return res;
        foreach (var jp in Directory.EnumerateFiles(BackupDir, "*.json", SearchOption.AllDirectories).OrderBy(File.GetLastWriteTimeUtc))
        {
            try
            {
                var r = LoadRecord(Path.ChangeExtension(jp, ".bin"));
                if (unitId is null || r.UnitId == unitId) res.Add(r);
            }
            catch (FirmwareException) { /* damaged backups are never offered */ }
        }
        return res;
    }

    /// <summary>Back up whatever is installed. Read twice: the two images must be identical.</summary>
    public BackupRecord BackupCurrent()
    {
        var info = Inspect();
        if (info.UnitId is null)
            throw new FirmwareException("The unit's ID could not be read, so a backup could not be tied to it. Nothing was changed.");
        _log($"Backing up {(info.Firmware.Length > 0 ? info.Firmware : "the installed firmware")} (unit {info.UnitId})...");
        Directory.CreateDirectory(BackupDir);
        var first = LoadRecord(_mf.Backup(BackupDir));
        var second = LoadRecord(_mf.Backup(BackupDir));
        if (first.Sha256 != second.Sha256)
            throw new FirmwareException("Two reads of the flash differ: check the USB cable and port. Nothing was changed.");
        foreach (var p in new[] { second.BinPath, Path.ChangeExtension(second.BinPath, ".json") })
        {
            try { File.Delete(p); } catch (IOException) { /* keep one copy of identical images */ }
        }
        _log($"Backup verified (two identical reads): {first.BinPath}");
        return first;
    }

    /// <summary>The write gate: a verified backup of exactly what the unit runs now.</summary>
    private BackupRecord RequireBackup(UnitInfo info)
    {
        if (info.UnitId is null) throw new FirmwareException("The unit's ID could not be read: no backup can be tied to it. Nothing was changed.");
        var recs = Backups(info.UnitId).Where(r => r.Firmware == info.Firmware).ToList();
        if (recs.Count == 0)
            throw new FirmwareException($"No verified backup of this unit's current firmware ({(info.Firmware.Length > 0 ? info.Firmware : "unknown")}). " +
                                        "Use 'Back up current firmware' first. Nothing was changed.");
        return recs[^1];
    }

    // ---- changes (each: backup gate + confirmation) -------------------------------------------------------------------

    public void InstallDcs(string package)
    {
        CheckPackage(package, stock: false);
        var info = Inspect();
        var rec = RequireBackup(info);
        if (!_confirm($"Install the DCS firmware on unit {info.UnitId}?\n\nNow running: {info.Firmware}\nBackup: {rec.BinPath}\n\nDo not unplug the FM-1 while it writes."))
        {
            _log("Cancelled; nothing was changed.");
            return;
        }
        _mf.Firmware(package);
        _log("DCS firmware installed. The unit restarts.");
    }

    public void RestoreBackup(string binPath, bool keepBootloader = false)
    {
        var rec = LoadRecord(binPath);                      // size + SHA-256 re-checked right now
        var info = Inspect();
        if (rec.UnitId.Length > 0 && info.UnitId is not null && rec.UnitId != info.UnitId)
            throw new FirmwareException($"This backup is of unit {rec.UnitId}, the connected unit is {info.UnitId}. Nothing was changed.");
        if (rec.UnitId.Length == 0)
            throw new FirmwareException("This backup has no unit ID, so it cannot be matched to this unit. Nothing was changed.");
        // A restore replaces the contents with a verified backup, so it is always allowed (also when the current firmware is
        // broken). M-Flasher saves what is on the unit now before it writes (we pass --backup-dir).
        if (!_confirm($"Restore the backup of {(rec.Firmware.Length > 0 ? rec.Firmware : "the unit")} ({rec.Saved})?\n\n" +
                      $"Now running: {(info.Firmware.Length > 0 ? info.Firmware : "unknown")}\n" +
                      "What is on the unit now is saved to the backup folder first.\n\nDo not unplug the FM-1 while it writes."))
        {
            _log("Cancelled; nothing was changed.");
            return;
        }
        _mf.Restore(binPath, keepBootloader);
        _log("Backup restored. The unit restarts.");
    }

    public void RestoreStock(string stockPackage, bool withBootloader = false)
    {
        string product = CheckPackage(stockPackage, stock: true);
        var info = Inspect();
        var rec = RequireBackup(info);
        if (!_confirm($"Put M-VAVE's stock firmware ({product}) back on unit {info.UnitId}?\n\nNow running: {info.Firmware}\nBackup: {rec.BinPath}\n\n" +
                      "Do not unplug the FM-1 while it writes."))
        {
            _log("Cancelled; nothing was changed.");
            return;
        }
        _mf.Firmware(stockPackage, withBootloader);
        _log("Stock firmware installed. The unit restarts.");
    }

    /// <summary>
    /// One-button switch. The unit runs the DCS firmware: put back the newest backup of anything else. It runs anything
    /// else: back that up (unless already done) and install the DCS firmware. The one confirmation stays.
    /// </summary>
    public void Switch(string dcsPackage)
    {
        static string Norm(string s) => s.Replace('_', ' ').Trim();
        string dcs = Norm(CheckPackage(dcsPackage, stock: false));
        var info = Inspect();
        if (info.UnitId is null) throw new FirmwareException("The unit's ID could not be read. Nothing was changed.");
        // the unit reports the identity without its last digit ("FM-1 770" for the package FM-1_7700)
        bool IsDcs(string running) => Norm(running) == dcs || Norm(running) + "0" == dcs;
        var mine = Backups(info.UnitId);
        if (IsDcs(info.Firmware))
        {
            var previous = mine.LastOrDefault(r => !IsDcs(r.Firmware))
                ?? throw new FirmwareException($"No backup of an earlier firmware for this unit in {BackupDir}. Nothing was changed.");
            _log($"Now DCS. Switching back to {previous.Firmware}...");
            RestoreBackup(previous.BinPath);
            return;
        }
        if (!mine.Any(r => r.Firmware == info.Firmware)) BackupCurrent();
        _log($"Now {info.Firmware}. Switching to DCS...");
        InstallDcs(dcsPackage);
    }

    // ---- packages --------------------------------------------------------------------------------------------------------

    private const int Blocks = 20, Blk = 30, Keep = 27;

    /// <summary>The package identity ("FM-1_906"): one marker byte after each of the first 20 blocks.</summary>
    public static string ProductOf(byte[] raw)
    {
        if (raw.Length < Blocks * Blk) throw new FirmwareException("not an FM-1 package (too short)");
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < Blocks; i++)
        {
            int m = raw[i * Blk + Keep];
            if (m != 0x7D) sb.Append((char)((m - i - 1) & 0xFF));
        }
        return sb.ToString();
    }

    /// <summary>M-VAVE's FM-1 firmware, any version: FM-1_0 and two digits (FM-1_016); FM-1_099 is m-bootloader's installer.</summary>
    public static bool IsStock(string product) => Regex.IsMatch(product, @"^FM-1_0\d\d$") && product != "FM-1_099";

    /// <summary>A readable .fwsc whose identity matches what is asked (stock: M-VAVE's FM-1_0xx; otherwise: not stock).</summary>
    public static string CheckPackage(string path, bool stock)
    {
        byte[] raw;
        try { raw = File.ReadAllBytes(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new FirmwareException($"cannot read {path}: {e.Message}"); }
        string name = Path.GetFileName(path);
        string product;
        try { product = ProductOf(raw); }
        catch (FirmwareException e) { throw new FirmwareException($"{name} is not an FM-1 package ({e.Message})"); }
        if (!Regex.IsMatch(product, @"^[^_]+_\d+$")) throw new FirmwareException($"{name} is not an FM-1 package (identity '{product}')");
        if (stock && !IsStock(product))
            throw new FirmwareException($"{name} is {product}, not M-VAVE's stock firmware (expected FM-1_0xx, e.g. FM-1_015 / FM-1_016)");
        if (!stock && IsStock(product))
            throw new FirmwareException($"{name} is M-VAVE's stock firmware ({product}), not the DCS one");
        return product;
    }
}
