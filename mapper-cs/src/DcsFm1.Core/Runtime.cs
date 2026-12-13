using DcsFm1.Core.DcsBios;

namespace DcsFm1.Core;

/// <summary>
/// Wiring: device links, mapping engine, DCS-BIOS transport. Port of dcsfm1/runtime.py.
/// Threading: the DCS-BIOS receiver thread feeds the decoder under <see cref="Lock"/>; OnInput and Tick take the
/// same lock before touching decoder state.
/// </summary>
public sealed class Runtime
{
    private readonly Func<double> _clock;
    private readonly double _t0;
    public object Lock { get; }
    public double LinkTimeoutS { get; set; }
    public HashSet<string> Conflicts { get; private set; } = [];
    public Action<string, InputEvent>? LearnHook { get; set; }
    /// <summary>Manual Macro mode: when set, FM-1 input goes here instead of DCS and the DCS screens pause.</summary>
    public Action<string, InputEvent>? Intercept { get; private set; }

    public void SetIntercept(Action<string, InputEvent>? intercept)
    {
        lock (Lock)
        {
            bool was = Intercept is not null;
            Intercept = intercept;
            if (was && intercept is null) { Engine.Repaint(); Engine.RefreshDisplays(); }
        }
    }

    public void Show(string uid, DisplayUpdate upd) => ShowOn(uid, upd);
    public void Focus(string uid, int page) => FocusOn(uid, page);
    public DeviceManager Devices { get; } = new();
    public MappingEngine Engine { get; }

    public Runtime(Profile profile, Catalog catalog, Func<byte[], bool> sendDatagram, ExportDecoder decoder,
                   object? @lock = null, double staleAfterS = 2.0, Func<double>? clock = null, double linkTimeoutS = 3.0)
    {
        _clock = clock ?? (() => Environment.TickCount64 / 1000.0);
        _t0 = _clock();
        LinkTimeoutS = linkTimeoutS;
        Lock = @lock ?? new object();
        Engine = new MappingEngine(profile, catalog, sendDatagram, new StateCache(decoder, staleAfterS), ShowOn, FocusOn,
                                   clock: _clock);
    }

    // ---- devices -------------------------------------------------------------------------------------------------------
    public DeviceLink AddPort(int portIndex, Action<byte[]> send)
    {
        var link = Devices.AddPort(portIndex, send, OnInput);
        link.Clock = _clock;
        link.LastRx = _clock();
        return link;
    }

    public HashSet<string> ConnectedUids() =>
        [.. Devices.Links.Where(l => l.Uid is not null && !l.Closed).Select(l => l.Uid!)];

    private DeviceLink? LinkFor(string uid) => Devices.Links.FirstOrDefault(l => l.Uid == uid && !l.Closed);

    private void OnInput(DeviceLink link, InputEvent ev)
    {
        if (LearnHook is not null && link.Uid is not null) LearnHook(link.Uid, ev);
        if (link.Uid is not null && Engine.Offline.Contains(link.Uid))   // talking again: re-evaluate now, keep this input
            CheckConnections();
        if (Intercept is { } intercept) { intercept(link.Uid ?? "", ev); return; }
        lock (Lock) Engine.OnInput(link.Uid ?? "", ev);
    }

    private void FocusOn(string uid, int page) => LinkFor(uid)?.Send(Msg.Focus, [(byte)(page & 0xFF)]);

    private void ShowOn(string uid, DisplayUpdate upd) => LinkFor(uid)?.Show(upd);

    // ---- RUN / STOP -----------------------------------------------------------------------------------------------------

    /// <summary>Returns validation errors; an empty list means RUN is active.</summary>
    public List<string> Run()
    {
        lock (Lock)
        {
            var errs = Engine.Run(ConnectedUids());
            if (errs.Count == 0) Engine.RefreshDisplays();
            return errs;
        }
    }

    public void Stop()
    {
        lock (Lock) Engine.Stop();
        foreach (var l in Devices.Links.Where(l => l.Uid is not null && !l.Closed))
            l.Show(new DisplayUpdate(0, "STOP", "----", "", 1));
    }

    /// <summary>Call about 10-30 Hz from the app loop: pushes changed or stale values.</summary>
    public int Tick()
    {
        lock (Lock)
        {
            if (Intercept is not null) return 0;
            Engine.FlushPending();
            return Engine.RefreshDisplays();
        }
    }

    /// <summary>
    /// Detect silent links (no frame within the timeout) and duplicate flash_uid conflicts. Affected devices go
    /// offline; they return automatically when frames resume. Also sends the Mapper heartbeat so firmware can
    /// detect a dead Mapper. Returns human-readable changes.
    /// </summary>
    public List<string> CheckConnections()
    {
        var changes = new List<string>();
        double now = _clock();
        var hb = new Heartbeat((uint)(long)((now - _t0) * 1000), 0);
        foreach (var l in Devices.Links.Where(l => l.Hello is not null && !l.Closed)) l.Send(Msg.Heartbeat, hb.Encode());
        var live = new Dictionary<string, int>();
        foreach (var l in Devices.Links.Where(l => l.Uid is not null && !l.Closed && now - l.LastRx <= LinkTimeoutS))
            live[l.Uid!] = live.GetValueOrDefault(l.Uid!) + 1;
        Conflicts = [.. live.Where(kv => kv.Value > 1).Select(kv => kv.Key)];
        lock (Lock)
        {
            foreach (var dev in Engine.Profile.Devices)
            {
                string uid = dev.DeviceId;
                bool ok = live.GetValueOrDefault(uid) == 1;
                bool wasOff = Engine.Offline.Contains(uid);
                string name = dev.Alias.Length > 0 ? dev.Alias : uid;
                if (!ok && !wasOff && Engine.Running)
                {
                    Engine.SetOffline(uid, true);
                    changes.Add($"{name}: offline ({(Conflicts.Contains(uid) ? "identity conflict" : "no signal")})");
                }
                else if (ok && wasOff)
                {
                    Engine.SetOffline(uid, false);
                    changes.Add($"{name}: back online");
                }
            }
        }
        return changes;
    }
}
