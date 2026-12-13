using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DcsFm1.Core.Flash;
using Xunit;

namespace DcsFm1.Core.Tests;

/// <summary>
/// Firmware switching rules against a simulated m-flasher (same commands and output shapes as m-flasher's
/// cli.rs). Proves OUR rules (backup gate, verification, matching units, packages) and the wrapper's parsing;
/// it does not prove M-Flasher's own USB behaviour on a real FM-1.
/// </summary>
public sealed class FirmwareTests : IDisposable
{
    private const string Uid = "0123456789abcdef";

    private sealed class FakeMFlasher(string dir) : IMFlasherRunner
    {
        public string Mode = "download", UnitId = Uid, Firmware = "FM-1_016", FlashId = "0xB36014", Model = "FM-1";
        public byte[] Flash = Seed("FM-1_016");
        public int Backups, Writes;
        public bool Flaky;
        public string? Fail;

        public static byte[] Seed(string product)
        {
            var h = SHA256.HashData(Encoding.ASCII.GetBytes(product));
            var b = new byte[1 << 20];
            for (int i = 0; i < b.Length; i++) b[i] = h[i % 32];
            return b;
        }

        private static int Refuse(Action<string> o, string m) { o("Refused: " + m); return 1; }

        private string WriteBackup(string d)
        {
            Directory.CreateDirectory(d);
            int n = ++Backups;
            var data = (byte[])Flash.Clone();
            if (Flaky && n % 2 == 0) data[100] ^= 0xFF;
            string path = Path.Combine(d, $"fm1-20261110-{n:D6}.bin");
            File.WriteAllBytes(path, data);
            var meta = new Dictionary<string, string>
            {
                ["model"] = "FM-1", ["firmware"] = Firmware, ["flash"] = FlashId, ["unit id"] = UnitId,
                ["sha256"] = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(), ["saved"] = $"20261110-{n:D6}",
            };
            File.WriteAllText(Path.ChangeExtension(path, ".json"), JsonSerializer.Serialize(meta));
            return path;
        }

        public int Run(IReadOnlyList<string> a, Action<string> o, TimeSpan t)
        {
            string cmd = a.Count > 0 ? a[0] : "";
            string? Opt(string n) { int i = a.ToList().IndexOf(n); return i >= 0 ? a[i + 1] : null; }
            if (cmd == "find")
            {
                if (Mode == "download") o("fake0\tWL82 UBOOT1.00");
                else if (Mode == "running") o("midi\tFM-1 (running; download-mode switches it)");
                return 0;
            }
            if (cmd == "download-mode")
            {
                if (Mode == "none") return Refuse(o, "no FM-1 or SMK-37 found on USB MIDI: is it switched on and connected?");
                if (Mode == "download") { o("A unit is already in download mode"); return 0; }
                Mode = "download";
                o("In download mode: fake0\tWL82 UBOOT1.00");
                return 0;
            }
            if (Mode == "none") return Refuse(o, "no unit in download mode found (a USB disk \"WL82 UBOOT1.00\")");
            if (Mode == "running") return Refuse(o, "the unit is running, not in download mode: `m-flasher download-mode` switches it");
            o("Connecting to fake0");
            switch (cmd)
            {
                case "info":
                    foreach (var (k, v) in new[] { ("model", Model), ("bootloader", "stock"), ("firmware", Firmware), ("app", "valid"),
                                                   ("chip key", "0x1234"), ("flash", FlashId), ("unit id", UnitId), ("loader", "ok") })
                        o($"  {k,-11} {v}");
                    return 0;
                case "backup":
                    o("Backup saved: " + WriteBackup(a.Count > 1 ? a[1] : dir));
                    return 0;
                case "firmware":
                {
                    if (Fail == "firmware") return Refuse(o, "simulated failure");
                    string product = FirmwareManager.ProductOf(File.ReadAllBytes(a[1]));
                    if (Opt("--backup-dir") is { } bd) o("Backup saved: " + WriteBackup(bd));
                    Flash = Seed(product); Firmware = product;
                    Mode = a.Contains("--restart") ? "running" : "download";
                    Writes++;
                    o("Installed " + product);
                    return 0;
                }
                case "restore":
                {
                    if (Fail == "restore") return Refuse(o, "simulated failure");
                    var meta = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(a[1], ".json"))).RootElement;
                    if (meta.GetProperty("unit id").GetString() != UnitId) return Refuse(o, "this backup is of another unit");
                    if (Opt("--backup-dir") is { } bd) o("Backup saved: " + WriteBackup(bd));
                    Flash = File.ReadAllBytes(a[1]);
                    Firmware = meta.GetProperty("firmware").GetString()!;
                    Mode = a.Contains("--restart") ? "running" : "download";
                    Writes++;
                    o("Restored");
                    return 0;
                }
            }
            return Refuse(o, "usage");
        }
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dcsfm1-fw-" + Guid.NewGuid().ToString("N"));
    private readonly FakeMFlasher _fake;
    private readonly FirmwareManager _mgr;
    private readonly string _dcs, _stock;
    private readonly List<string> _asked = [], _logs = [];
    private bool _answer = true;

    public FirmwareTests()
    {
        Directory.CreateDirectory(_dir);
        _fake = new FakeMFlasher(_dir);
        _mgr = new FirmwareManager(new MFlasher(_fake, _logs.Add), Path.Combine(_dir, "backups"), _logs.Add, m => { _asked.Add(m); return _answer; });
        _dcs = Path.Combine(_dir, "dcsfm1.fwsc");
        _stock = Path.Combine(_dir, "stock.fwsc");
        File.WriteAllBytes(_dcs, Package("FM-1_7700"));
        File.WriteAllBytes(_stock, Package("FM-1_015"));
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static byte[] Package(string product)
    {
        var raw = new byte[0x2000 + 20];
        for (int i = 0; i < raw.Length; i++) raw[i] = (byte)(i * 7);
        for (int i = 0; i < 20; i++) raw[i * 30 + 27] = i < product.Length ? (byte)(product[i] + i + 1) : (byte)0x7D;
        return raw;
    }

    // ---- backup --------------------------------------------------------------------------------------------------------

    [Fact]
    public void Backup_IsVerified_Unique_AndTiedToTheUnit()
    {
        var rec = _mgr.BackupCurrent();
        Assert.Equal((Uid, "FM-1_016"), (rec.UnitId, rec.Firmware));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(_fake.Flash)).ToLowerInvariant(), rec.Sha256);
        Assert.Single(_mgr.Backups(Uid));                          // the second identical read was dropped
        Assert.Empty(_mgr.Backups("ffffffffffffffff"));
    }

    [Fact]
    public void UnstableReads_AreRefused() { _fake.Flaky = true; Assert.Throws<FirmwareException>(() => _mgr.BackupCurrent()); }

    [Fact]
    public void RunningUnit_IsSwitchedToDownloadMode()
    {
        _fake.Mode = "running";
        _mgr.BackupCurrent();
        Assert.Equal("download", _fake.Mode);
        Assert.Contains(_logs, l => l.Contains("download mode"));
    }

    [Fact]
    public void NoUnit_GivesAHint()
    {
        _fake.Mode = "none";
        var e = Assert.Throws<FirmwareException>(() => _mgr.BackupCurrent());
        Assert.Contains("OCT-", e.Message);
    }

    [Fact]
    public void UnknownUnitId_IsRefused() { _fake.UnitId = "–"; Assert.Throws<FirmwareException>(() => _mgr.BackupCurrent()); }

    // ---- the install gate -------------------------------------------------------------------------------------------------

    [Fact]
    public void Switch_GoesToDcs_AndBack()
    {
        var orig = (byte[])_fake.Flash.Clone();
        _mgr.Switch(_dcs);                       // backs up by itself, then installs
        Assert.Equal("FM-1_7700", _fake.Firmware);
        _fake.Firmware = "FM-1 770";             // what a real unit reports for FM-1_7700
        _mgr.Switch(_dcs);                       // back to what was there before
        Assert.Equal(orig, _fake.Flash);
        Assert.Equal(2, _fake.Writes);
        Assert.Equal(2, _asked.Count);           // one confirmation per switch
    }

    [Fact]
    public void NoBackup_NoInstall()
    {
        var before = (byte[])_fake.Flash.Clone();
        Assert.Throws<FirmwareException>(() => _mgr.InstallDcs(_dcs));
        Assert.Equal(before, _fake.Flash);
        Assert.Equal(0, _fake.Writes);
    }

    [Fact]
    public void BackupThenInstallDcs()
    {
        var orig = (byte[])_fake.Flash.Clone();
        _mgr.BackupCurrent();
        _mgr.InstallDcs(_dcs);
        Assert.Equal("FM-1_7700", _fake.Firmware);
        Assert.NotEqual(orig, _fake.Flash);
        Assert.Contains("FM-1_016", _asked[0]);                    // the user is told what is replaced
    }

    [Fact]
    public void DeclinedConfirmation_ChangesNothing()
    {
        _mgr.BackupCurrent();
        _answer = false;
        _mgr.InstallDcs(_dcs);
        Assert.Equal(0, _fake.Writes);
        Assert.Equal("FM-1_016", _fake.Firmware);
    }

    [Fact]
    public void CustomFirmwareUnit_NeedsItsOwnBackup()
    {
        _mgr.BackupCurrent();                                      // backup of FM-1_016
        _fake.Firmware = "SLOOP_100";                              // the unit now runs something else
        var e = Assert.Throws<FirmwareException>(() => _mgr.InstallDcs(_dcs));
        Assert.Contains("SLOOP_100", e.Message);
        _mgr.BackupCurrent();                                      // backed up as it is now
        _mgr.InstallDcs(_dcs);
        Assert.Equal("FM-1_7700", _fake.Firmware);
    }

    [Fact]
    public void AnotherUnitsBackup_DoesNotUnlock()
    {
        _mgr.BackupCurrent();
        _fake.UnitId = "aaaaaaaaaaaaaaaa";
        Assert.Throws<FirmwareException>(() => _mgr.InstallDcs(_dcs));
    }

    [Fact]
    public void WrongPackages_AreRefused()
    {
        _mgr.BackupCurrent();
        Assert.Throws<FirmwareException>(() => _mgr.InstallDcs(_stock));            // stock is not the DCS firmware
        string junk = Path.Combine(_dir, "junk.fwsc");
        File.WriteAllBytes(junk, "hello"u8.ToArray());
        Assert.Throws<FirmwareException>(() => _mgr.InstallDcs(junk));
        Assert.Throws<FirmwareException>(() => _mgr.InstallDcs(Path.Combine(_dir, "missing.fwsc")));
        Assert.Equal(0, _fake.Writes);
    }

    [Fact]
    public void ToolFailure_IsReported()
    {
        _mgr.BackupCurrent();
        _fake.Fail = "firmware";
        Assert.Throws<MFlasherException>(() => _mgr.InstallDcs(_dcs));
    }

    // ---- restore ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void RestoreBackup_BringsTheOriginalBack()
    {
        var orig = (byte[])_fake.Flash.Clone();
        var rec = _mgr.BackupCurrent();
        _mgr.InstallDcs(_dcs);
        Assert.NotEqual(orig, _fake.Flash);
        _mgr.RestoreBackup(rec.BinPath);
        Assert.Equal(orig, _fake.Flash);
        Assert.Equal("FM-1_016", _fake.Firmware);
    }

    [Fact]
    public void Restore_ChecksUnitAndIntegrity()
    {
        var rec = _mgr.BackupCurrent();
        _fake.UnitId = "aaaaaaaaaaaaaaaa";
        Assert.Throws<FirmwareException>(() => _mgr.RestoreBackup(rec.BinPath));
        _fake.UnitId = Uid;
        using (var f = new FileStream(rec.BinPath, FileMode.Open, FileAccess.Write)) { f.Seek(500, SeekOrigin.Begin); f.Write([0, 1]); }
        Assert.Throws<FirmwareException>(() => _mgr.RestoreBackup(rec.BinPath));
        Assert.Throws<FirmwareException>(() => FirmwareManager.LoadRecord(rec.BinPath));
        Assert.Empty(_mgr.Backups(Uid));                           // a damaged backup is never offered
    }

    [Fact]
    public void Restore_SavesWhatIsOnTheUnitFirst()
    {
        var rec = _mgr.BackupCurrent();
        _fake.Firmware = "SLOOP_100";                              // something not backed up is installed
        _mgr.RestoreBackup(rec.BinPath);                           // still allowed: a verified backup replaces it
        Assert.Equal("FM-1_016", _fake.Firmware);
        Assert.Contains(_mgr.Backups(Uid), r => r.Firmware == "SLOOP_100");
    }

    [Fact]
    public void RestoreStock_NeedsStockPackageAndBackup()
    {
        Assert.Throws<FirmwareException>(() => _mgr.RestoreStock(_stock));          // no backup yet
        _mgr.BackupCurrent();
        Assert.Throws<FirmwareException>(() => _mgr.RestoreStock(_dcs));            // the DCS package is not stock
        _mgr.RestoreStock(_stock);
        Assert.Equal("FM-1_015", _fake.Firmware);
    }

    // ---- package identity (same values as the Python / fm1_install.py rules) -------------------------------------------------

    [Theory]
    [InlineData("FM-1_015", true)]
    [InlineData("FM-1_016", true)]
    [InlineData("FM-1_099", false)]
    [InlineData("FM-1_7700", false)]
    [InlineData("SLOOP_100", false)]
    [InlineData("FM-1_15", false)]
    public void IsStock_FollowsTheInstallerRule(string product, bool stock) => Assert.Equal(stock, FirmwareManager.IsStock(product));

    [Fact]
    public void ProductOf_DecodesTheMarkerBytes()
    {
        Assert.Equal("FM-1_7700", FirmwareManager.ProductOf(Package("FM-1_7700")));
        Assert.Throws<FirmwareException>(() => FirmwareManager.ProductOf(new byte[10]));
    }

    // ---- the real m-flasher, read-only commands, when it is built on this PC -------------------------------------------------------

    [Fact]
    public void RealMFlasher_StartsAndListsUnits_WhenBuilt()
    {
        var exe = MFlasher.FindExe();
        if (exe is null) return;                                    // not built here
        var mf = new MFlasher(new ProcessRunner(exe), null, _dir);
        Assert.NotNull(mf.Find());
        var lines = new List<string>();
        Assert.Equal(0, new ProcessRunner(exe).Run(["--version"], lines.Add, TimeSpan.FromSeconds(30)));
        Assert.Matches(@"^\d+\.\d+\.\d+", lines[0]);
    }
}
