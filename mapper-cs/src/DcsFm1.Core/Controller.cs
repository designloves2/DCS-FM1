using System.Collections.Concurrent;
using DcsFm1.Core.DcsBios;

namespace DcsFm1.Core;

public sealed record DeviceRow(string Uid, string Alias, string State);

/// <summary>
/// Application controller: owns I/O objects and the profile; UI-framework free. Port of dcsfm1/controller.py.
/// MIDI bytes arrive on driver threads: they are queued and fed to the links by <see cref="Pump"/> on the UI thread.
/// </summary>
public sealed class AppController : IDisposable
{
    public const string Module = "FA-18C_hornet";

    private readonly ConcurrentQueue<(DeviceLink Link, byte[] Data)> _rx = new();
    private readonly List<IMidiPort> _ports = [];
    private readonly Dictionary<IMidiPort, DeviceLink> _portLinks = [];
    private bool _learning;
    private double _lastScan = -1e9, _lastAutoRun = -1e9;
    private string? _savedJson;
    private bool _autoRunNoted, _userStopped;

    /// <summary>The engine works from an index built at RUN: rebuild it after mappings change.</summary>
    private void Reindex()
    {
        if (!Runtime.Engine.Running) return;
        var errs = Runtime.Run();
        if (errs.Count > 0) Note($"RUN stopped: {errs[0]}");
    }

    public Catalog Catalog { get; }
    public Profile Profile { get; } = new();
    public ExportDecoder Decoder { get; } = new();
    public CommandSender Sender { get; }
    public ExportReceiver Receiver { get; }
    public Runtime Runtime { get; }
    public IMidiBackend? Midi { get; set; }
    public string? RxError { get; private set; }
    public List<string> Messages { get; } = [];
    public event Action<string>? MessageAdded;
    private (string Uid, string Type, int Id)? _pending;
    public (string Uid, string Type, int Id)? PendingLearn { get { lock (Gate) return _pending; } private set { lock (Gate) _pending = value; } }
    /// <summary>One lock for profile, engine and decoder: the core thread, the DCS-BIOS receiver and the UI take turns on it.</summary>
    public object Gate => Runtime.Lock;
    /// <summary>Raised on the MIDI driver thread the moment bytes are queued: wakes the core thread.</summary>
    public event Action? InputQueued;
    private CoreLoop? _core;
    public Func<double> Clock { get; set; } = () => Environment.TickCount64 / 1000.0;
    /// <summary>The profile that is loaded at start and saved automatically (null: no persistence).</summary>
    public string? ProfilePath { get; set; }
    /// <summary>Press RUN by itself as soon as the profile is valid and every FM-1 of it is online.</summary>
    public bool AutoRun { get; set; }
    public double RescanEverySeconds { get; set; } = 3.0;

    public AppController(string? dcsBiosDir = null, bool multicast = true, int cmdPort = CommandSender.Port,
                         int exportPort = ExportReceiver.ExportPort, IMidiBackend? midi = null)
    {
        Catalog = Catalog.LoadModule(Module, dcsBiosDir);
        Midi = midi;
        Sender = new CommandSender(port: cmdPort) { Log = Note };
        object gate = new();
        Receiver = new ExportReceiver(Decoder, gate, exportPort, multicast ? ExportReceiver.Group : null);
        Runtime = new Runtime(Profile, Catalog, Sender.Send, Decoder, gate);
    }

    /// <summary>DCS mode needs the control list DCS-BIOS ships. Read it again after DCS-BIOS was installed.</summary>
    public bool ReloadCatalog(string? dcsBiosDir = null)
    {
        var fresh = Catalog.LoadModule(Module, dcsBiosDir);
        lock (Gate) foreach (var c in fresh.Controls) Catalog.Add(c);
        return HasDcsBios;
    }

    public bool HasDcsBios => Catalog.Controls.Count > 0;

    public void Note(string s)
    {
        lock (Messages) Messages.Add(s);
        MessageAdded?.Invoke(s);
    }

    // ---- DCS-BIOS I/O -------------------------------------------------------------------------------------------------

    public bool StartDcsBios()
    {
        try
        {
            Receiver.Start();
            Note($"DCS-BIOS export listener on :{Receiver.BoundPort}");
            return true;
        }
        catch (Exception e) when (e is System.Net.Sockets.SocketException or InvalidOperationException)
        {
            RxError = e.Message;
            Note($"DCS-BIOS listener failed: {e.Message}");
            return false;
        }
    }

    /// <summary>error | waiting | stale | live</summary>
    public string DcsBiosState()
    {
        if (RxError is not null) return "error";
        if (Decoder.LastFrameTime is null) return "waiting";
        return Runtime.Engine.Cache!.IsStale() ? "stale" : "live";
    }

    // ---- devices ----------------------------------------------------------------------------------------------------------

    public DeviceLink AddLink(Action<byte[]> send)
    {
        var link = Runtime.AddPort(Runtime.Devices.Links.Count, send);
        link.HelloAccepted += DeviceSeen;
        return link;
    }

    private void DeviceSeen(DeviceLink link)
    {
        string uid = link.Uid!;
        lock (Gate)
        {
            if (Profile.Devices.All(d => d.DeviceId != uid))
                Profile.Devices.Add(new DeviceProfile { DeviceId = uid, Alias = $"FM-1 {uid[..6]}" });
        }
        Note($"device {uid[..8]} connected");
    }

    public int ScanPorts()
    {
        ReleasePorts();
        _lastScan = Clock();
        if (Midi is null) { Note("no MIDI backend"); return 0; }
        List<(int In, int Out, string Name)> pairs;
        try { pairs = MidiPairing.Pair(Midi.Inputs(), Midi.Outputs()); }
        catch (Exception e) { Note($"MIDI scan failed: {e.Message}"); return 0; }
        foreach (var (i, o, name) in pairs)
        {
            IMidiPort port;
            try { port = Midi.Open(i, o, name); }
            catch (Exception e) { Note($"cannot open {name}: {e.Message}"); continue; }
            var link = AddLink(port.Send);
            port.BytesReceived += data => { _rx.Enqueue((link, data)); InputQueued?.Invoke(); };
            _ports.Add(port);
            _portLinks[port] = link;
            link.Send(Msg.HelloReq);                    // a device that booted before the Mapper opened the port says HELLO again
            Note($"opened {name}");
        }
        return _ports.Count;
    }

    /// <summary>Close the FM-1 MIDI ports (another tool, e.g. M-Flasher, needs the unit).</summary>
    public void ReleasePorts()
    {
        foreach (var p in _ports) p.Dispose();
        _ports.Clear();
        _portLinks.Clear();
        Runtime.Devices.Links.Clear();
        while (_rx.TryDequeue(out _)) { }
    }

    /// <summary>Start the real-time thread (the app does; tests may call <see cref="Pump"/> by hand instead).</summary>
    public void StartCore() => _core ??= new CoreLoop(this);

    /// <summary>Feed MIDI bytes that arrived on driver threads to their links. Runs on the core thread.</summary>
    public int ProcessInput() => Pump();

    /// <summary>Feed queued MIDI bytes to their links (single consumer: the core thread, or a test).</summary>
    public int Pump()
    {
        int n = 0;
        while (_rx.TryDequeue(out var item))
        {
            item.Link.Feed(item.Data);
            n++;
        }
        return n;
    }

    // ---- background upkeep (call about once a second) ----------------------------------------------------------------------

    /// <summary>
    /// Hot-plug and housekeeping: replace dead ports and open newly plugged FM-1s (rescan at most every
    /// <see cref="RescanEverySeconds"/>), start RUN by itself when asked, and save the profile when it changed.
    /// </summary>
    public void Maintain()
    {
        double now = Clock();
        if (Midi is not null && now - _lastScan >= RescanEverySeconds)
        {
            bool faulted = _ports.Any(p => p.Faulted);
            int want;
            try { want = MidiPairing.Pair(Midi.Inputs(), Midi.Outputs()).Count; } catch (Exception) { want = _ports.Count; }
            if (faulted || want != _ports.Count)
            {
                foreach (var p in _ports.Where(p => p.Faulted)) if (_portLinks.TryGetValue(p, out var l)) l.Closed = true;
                Note(faulted ? "an FM-1 port failed (unplugged?): scanning again" : "FM-1 ports changed: scanning");
                ScanPorts();
            }
            else _lastScan = now;
        }
        if (AutoRun && !_userStopped && !Runtime.Engine.Running && now - _lastAutoRun >= 2.0)
        {
            _lastAutoRun = now;
            var errs = Runtime.Run();
            if (errs.Count == 0) { Note("RUN (automatic)"); _autoRunNoted = false; }
            else if (!_autoRunNoted) { _autoRunNoted = true; Note($"automatic RUN waits: {errs[0]}"); }
        }
        SaveProfileIfChanged();
    }

    /// <summary>Load the saved profile (if any) so mappings survive restarts. Returns true when one was loaded.</summary>
    public bool LoadSavedProfile()
    {
        if (ProfilePath is null || !File.Exists(ProfilePath)) { _savedJson = Profile.ToJson(); return false; }
        try
        {
            LoadProfile(ProfilePath);
            _savedJson = Profile.ToJson();
            Note($"profile loaded: {Path.GetFileName(ProfilePath)}");
            return true;
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException or FormatException)
        {
            Note($"saved profile ignored: {e.Message}");
            _savedJson = Profile.ToJson();
            return false;
        }
    }

    /// <summary>Write the profile when it differs from what was last saved (atomic: temp file, then replace).</summary>
    public bool SaveProfileIfChanged()
    {
        if (ProfilePath is null) return false;
        string json;
        lock (Gate) json = Profile.ToJson();
        if (json == _savedJson) return false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(ProfilePath))!);
            string tmp = ProfilePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, ProfilePath, overwrite: true);
            _savedJson = json;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Note($"profile could not be saved: {e.Message}");
            return false;
        }
    }

    public List<DeviceRow> Devices()
    {
        var eng = Runtime.Engine;
        var live = Runtime.ConnectedUids();
        var rows = new List<DeviceRow>();
        lock (Gate) foreach (var d in Profile.Devices)
        {
            string st = "offline";
            if (live.Contains(d.DeviceId))
                st = Runtime.Conflicts.Contains(d.DeviceId) ? "conflict" : eng.Offline.Contains(d.DeviceId) ? "no signal" : "online";
            rows.Add(new DeviceRow(d.DeviceId, d.Alias, st));
        }
        return rows;
    }

    // ---- mapping edits ---------------------------------------------------------------------------------------------------------

    public DeviceProfile? DeviceProfile(string uid) => Profile.Devices.FirstOrDefault(d => d.DeviceId == uid);

    public void StartLearn(string uid)
    {
        PendingLearn = null;
        _learning = true;
        Runtime.LearnHook = (u, ev) => Learn(uid, u, ev);
    }

    private void Learn(string want, string uid, InputEvent ev)
    {
        if (!_learning || uid != want) return;
        string? t = ev.Kind switch { Msg.KindButton => "button", Msg.KindEncoder => "encoder", Msg.KindPot => "pot", _ => null };
        if (t == "button" && ev.Value != 1) return;
        if (t is null) return;
        PendingLearn = (uid, t, ev.InputId);
        _learning = false;
        Runtime.LearnHook = null;
        Note($"learned {t} {ev.InputId}");
    }

    public Mapping Assign(string uid, string inputType, int inputId, string controlId)
    {
        lock (Gate)
        {
            var mp = AssignLocked(uid, inputType, inputId, controlId);
            Reindex();                              // usable at once, also while running
            return mp;
        }
    }

    private Mapping AssignLocked(string uid, string inputType, int inputId, string controlId)
    {
        var dev = DeviceProfile(uid) ?? throw new KeyNotFoundException(uid);
        var ctrl = Catalog.ById[controlId];
        var used = dev.Mappings.Where(m => m.Display.Enabled).Select(m => m.Display.Page).ToHashSet();
        int page = Enumerable.Range(0, 256).First(p => !used.Contains(p));
        var existing = dev.Mappings.FirstOrDefault(m => m.InputType == inputType && m.InputId == inputId);
        if (existing is not null) { dev.Mappings.Remove(existing); page = existing.Display.Page; }
        var (cw, ccw, press, release) = MappingRules.DefaultActions(inputType, ctrl);
        var mp = new Mapping
        {
            MappingId = $"{inputType}{inputId}", InputType = inputType, InputId = inputId, ControlId = controlId,
            Clockwise = cw, Counterclockwise = ccw, Press = press, Release = release,
            Display = new DisplayCfg { Page = page, Label = controlId.Length > 16 ? controlId[..16] : controlId },
        };
        dev.Mappings.Add(mp);
        return mp;
    }

    public void DeleteMapping(string uid, string mappingId)
    {
        lock (Gate)
        {
            DeviceProfile(uid)?.Mappings.RemoveAll(m => m.MappingId == mappingId);
            Reindex();
        }
    }

    // ---- profile files ----------------------------------------------------------------------------------------------------------

    public void SaveProfile(string path) => File.WriteAllText(path, Profile.ToJson());

    public void LoadProfile(string path) => LoadProfileJson(File.ReadAllText(path));

    public void LoadProfileJson(string json)
    {
        var p = Profile.FromJson(json);
        lock (Gate)
        {
            Profile.ProfileName = p.ProfileName;
            Profile.Aircraft = p.Aircraft;
            Profile.Devices.Clear();                    // keep the object: runtime and engine share it
            Profile.Devices.AddRange(p.Devices);
            Reindex();
        }
    }

    // ---- run control --------------------------------------------------------------------------------------------------------------

    public List<string> Run()
    {
        _userStopped = false;
        var errs = Runtime.Run();
        Note(errs.Count == 0 ? "RUN" : $"RUN refused: {errs.Count} problem(s)");
        return errs;
    }

    public void Stop()
    {
        _userStopped = true;                        // STOP stays STOP until RUN is pressed
        Runtime.Stop();
        Note("STOP");
    }

    public void Dispose()
    {
        _core?.Dispose();
        SaveProfileIfChanged();
        Runtime.Stop();
        ReleasePorts();
        Receiver.Dispose();
        Sender.Dispose();
    }
}
