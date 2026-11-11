using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace DcsFm1.Core.Flash;

/// <summary>M-Flasher refused, failed, or could not be started.</summary>
public sealed class MFlasherException(string message) : Exception(message);

public sealed record Unit(string Kind, string Path, string Text);   // Kind: "download" (chip download mode) or "midi" (running)

public sealed class UnitInfo(IReadOnlyDictionary<string, string> fields)
{
    public IReadOnlyDictionary<string, string> Fields { get; } = fields;
    private string F(string k) => Fields.TryGetValue(k, out var v) ? v : "";
    public string? UnitId => Regex.IsMatch(F("unit id"), "^[0-9a-fA-F]{16}$") ? F("unit id") : null;
    public string Firmware => F("firmware");
    public string FlashId => F("flash");
    public string Model => F("model");
}

/// <summary>Runs the m-flasher command line and streams its output lines. Fakeable for tests.</summary>
public interface IMFlasherRunner
{
    /// <returns>the process exit code</returns>
    int Run(IReadOnlyList<string> args, Action<string> onLine, TimeSpan timeout);
}

/// <summary>Starts the real tool. Progress lines use '\r', so output is split on both '\r' and '\n'.</summary>
public sealed class ProcessRunner(string exe) : IMFlasherRunner
{
    public int Run(IReadOnlyList<string> args, Action<string> onLine, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process p;
        try { p = Process.Start(psi) ?? throw new MFlasherException($"cannot start {exe}"); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new MFlasherException($"cannot start {exe}: {e.Message}");
        }
        using (p)
        {
            p.StandardInput.Close();
            var gate = new object();
            void Pump(StreamReader r)
            {
                var sb = new StringBuilder();
                int c;
                while ((c = r.Read()) >= 0)
                {
                    if (c is '\r' or '\n')
                    {
                        if (sb.ToString().Trim().Length > 0) lock (gate) onLine(sb.ToString().TrimEnd());
                        sb.Clear();
                    }
                    else sb.Append((char)c);
                }
                if (sb.ToString().Trim().Length > 0) lock (gate) onLine(sb.ToString().TrimEnd());
            }
            var t1 = Task.Run(() => Pump(p.StandardOutput));
            var t2 = Task.Run(() => Pump(p.StandardError));
            if (!p.WaitForExit(timeout))
            {
                try { p.Kill(true); } catch (InvalidOperationException) { /* already gone */ }
            }
            Task.WaitAll([t1, t2], TimeSpan.FromSeconds(5));
            return p.ExitCode;
        }
    }
}

/// <summary>
/// Thin wrapper around the M-Flasher command line (MIT, github.com/jvitkauskas/m-flasher). M-Flasher does the USB
/// work and its own safety checks (automatic backup before the first write, verification). This class only builds
/// command lines and parses the few things we need; it never writes flash itself.
/// </summary>
public sealed class MFlasher(IMFlasherRunner runner, Action<string>? log = null, string? backupDir = null)
{
    private readonly Action<string> _log = log ?? (_ => { });
    public string? BackupDir { get; set; } = backupDir;

    public static string? FindExe()
    {
        var env = Environment.GetEnvironmentVariable("MFLASHER_EXE");
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var prog = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var candidates = new[]
        {
            env, @"C:\AI\fm1-firmware\m-flasher\target\release\m-flasher.exe",
            Path.Combine(AppContext.BaseDirectory, "m-flasher.exe"),
            Path.Combine(local, "M-Flasher", "m-flasher.exe"), Path.Combine(local, "M-Flasher", "M-Flasher.exe"),
            Path.Combine(prog, "M-Flasher", "M-Flasher.exe"),
        };
        return candidates.FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));
    }

    private List<string> Run(List<string> args, double timeoutS = 120)
    {
        var lines = new List<string>();
        _log("> m-flasher " + string.Join(' ', args));
        int code = runner.Run(args, l => { lock (lines) lines.Add(l); _log(l); }, TimeSpan.FromSeconds(timeoutS));
        if (code != 0)
        {
            var msg = lines.LastOrDefault(l => l.StartsWith("Refused:") || l.StartsWith("error") || l.StartsWith("Error"))
                      ?? lines.LastOrDefault() ?? $"m-flasher exited with code {code}";
            throw new MFlasherException(msg);
        }
        return lines;
    }

    private List<string> DirArgs => BackupDir is null ? [] : ["--backup-dir", BackupDir];

    public List<Unit> Find()
    {
        var units = new List<Unit>();
        foreach (var l in Run(["find"], 30))
        {
            int tab = l.IndexOf('\t');
            if (tab < 0) continue;
            string path = l[..tab];
            units.Add(new Unit(path == "midi" ? "midi" : "download", path, l[(tab + 1)..]));
        }
        return units;
    }

    public void DownloadMode() => Run(["download-mode"], 60);

    public void Restart() => Run(["restart"], 120);

    public UnitInfo Info()
    {
        var fields = new Dictionary<string, string>();
        foreach (var l in Run(["info", .. DirArgs], 60))
        {
            var m = Regex.Match(l, @"^  (\S[^\t]*?)\s{2,}(.*)$");
            if (m.Success && !l.StartsWith("    ")) fields[m.Groups[1].Value.Trim()] = m.Groups[2].Value.Trim();
        }
        if (fields.Count == 0) throw new MFlasherException("m-flasher info returned nothing: is the unit in download mode?");
        return new UnitInfo(fields);
    }

    public string Backup(string directory)
    {
        foreach (var l in Run(["backup", directory], 300))
        {
            var m = Regex.Match(l, "^Backup saved: (.+)$");
            if (m.Success) return m.Groups[1].Value.Trim();
        }
        throw new MFlasherException("m-flasher did not report where the backup was saved");
    }

    public void Firmware(string package, bool withBootloader = false, bool wipeSettings = false)
    {
        var args = new List<string> { "firmware", package, "--yes", "--restart" };
        args.AddRange(DirArgs);
        if (withBootloader) args.Add("--with-bootloader");
        if (wipeSettings) args.Add("--wipe-settings");
        Run(args, 900);
    }

    public void Restore(string backupBin, bool keepBootloader = false)
    {
        var args = new List<string> { "restore", backupBin, "--yes", "--restart" };
        args.AddRange(DirArgs);
        if (keepBootloader) args.Add("--keep-bootloader");
        Run(args, 900);
    }
}
