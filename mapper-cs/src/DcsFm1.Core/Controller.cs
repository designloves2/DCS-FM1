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
    private bool _learning;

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
    public (string Uid, string Type, int Id)? PendingLearn { get; private set; }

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
        if (Profile.Devices.All(d => d.DeviceId != uid))
            Profile.Devices.Add(new DeviceProfile { DeviceId = uid, Alias = $"FM-1 {uid[..6]}" });
        Note($"device {uid[..8]} connected");
    }

    public int ScanPorts()
    {
        ReleasePorts();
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
            port.BytesReceived += data => _rx.Enqueue((link, data));
            _ports.Add(port);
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
        Runtime.Devices.Links.Clear();
        while (_rx.TryDequeue(out _)) { }
    }

    /// <summary>Feed MIDI bytes that arrived on driver threads. Call from the UI thread every few ms.</summary>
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

    public List<DeviceRow> Devices()
    {
        var eng = Runtime.Engine;
        var live = Runtime.ConnectedUids();
        var rows = new List<DeviceRow>();
        foreach (var d in Profile.Devices)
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

    public void DeleteMapping(string uid, string mappingId) =>
        DeviceProfile(uid)?.Mappings.RemoveAll(m => m.MappingId == mappingId);

    // ---- profile files ----------------------------------------------------------------------------------------------------------

    public void SaveProfile(string path) => File.WriteAllText(path, Profile.ToJson());

    public void LoadProfile(string path)
    {
        var p = Profile.FromJson(File.ReadAllText(path));
        Profile.ProfileName = p.ProfileName;
        Profile.Aircraft = p.Aircraft;
        Profile.Devices.Clear();                        // keep the object: runtime and engine share it
        Profile.Devices.AddRange(p.Devices);
    }

    // ---- run control --------------------------------------------------------------------------------------------------------------

    public List<string> Run()
    {
        var errs = Runtime.Run();
        Note(errs.Count == 0 ? "RUN" : $"RUN refused: {errs.Count} problem(s)");
        return errs;
    }

    public void Stop()
    {
        Runtime.Stop();
        Note("STOP");
    }

    public void Dispose()
    {
        Runtime.Stop();
        ReleasePorts();
        Receiver.Dispose();
        Sender.Dispose();
    }
}
