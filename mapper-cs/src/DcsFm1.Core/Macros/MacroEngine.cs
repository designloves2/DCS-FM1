using System.Collections.Concurrent;

namespace DcsFm1.Core.Macros;

/// <summary>The part that touches Windows (SendInput); tests use a fake.</summary>
public interface IInputSender
{
    void Send(Step step);
}

/// <summary>
/// Turns FM-1 events into key and mouse steps. Macros run on their own thread, so a "wait" never delays the
/// FM-1 input thread. Keys that are held down are always released (release, mode change, dispose).
/// </summary>
public sealed class MacroEngine : IDisposable
{
    public const int PotStep = 6;                     // MASTER: one up/down action per this much travel

    private readonly IInputSender _sender;
    private readonly BlockingCollection<IReadOnlyList<Step>> _queue = new(64);
    private readonly Thread _worker;
    private readonly Dictionary<int, IReadOnlyList<Step>> _held = [];   // button id -> steps that let go
    private readonly Dictionary<int, MacroBinding?> _waiting = [];      // button id -> short action decided on release
    private readonly HashSet<int> _down = [], _consumed = [];           // held buttons; those used as a layer key
    private readonly Dictionary<int, Tap> _taps = [];                   // released once, a second press may follow
    public const int DoubleMs = 300;

    private sealed class Tap(MacroBinding? shortAction)
    {
        public MacroBinding? Short { get; } = shortAction;
        public Timer Timer = null!;
    }
    private int _pot = -1;
    private volatile bool _disposed;

    public MacroProfile Profile { get; set; }
    /// <summary>Exe name of the foreground app; null when the Mapper itself is in front (then nothing is typed).</summary>
    public string? ForegroundApp { get; set; }
    /// <summary>Raised for every binding that fires, for the FM-1 screen and the log.</summary>
    public Action<MacroBinding>? Fired { get; set; }
    public Action<string>? Log { get; set; }

    public MacroEngine(IInputSender sender, MacroProfile profile)
    {
        _sender = sender;
        Profile = profile;
        _worker = new Thread(Work) { IsBackground = true, Name = "dcsfm1-macro" };
        _worker.Start();
    }

    /// <summary>The binding for an input: with a held button first (layer), then plain.</summary>
    private MacroBinding? Find(string input, int self = -1)
    {
        foreach (int held in _down)
            if (held != self && FindExact($"{input}@button:{held}") is { } layered) { _consumed.Add(held); return layered; }
        return FindExact(input);
    }

    private MacroBinding? FindExact(string input) =>
        ForegroundApp is null ? null
        : Profile.For(ForegroundApp)?.Bindings.FirstOrDefault(b => b.Input == input && b.Action.Trim().Length > 0)
          ?? Profile.Apps.FirstOrDefault(a => a.Process == "*")?.Bindings.FirstOrDefault(b => b.Input == input && b.Action.Trim().Length > 0);

    private bool IsLayerKey(int id) =>
        Profile.Apps.Any(a => a.Bindings.Any(b => b.Input.EndsWith($"@button:{id}", StringComparison.Ordinal)));

    public void OnInput(InputEvent ev)
    {
        lock (_held)
        {
            int id = ev.InputId;
            switch (ev.Kind)
            {
                case Msg.KindEncoder:
                    var turn = Find($"encoder:{id}:{(ev.Value > 0 ? "cw" : "ccw")}");
                    if (turn is not null) Run(turn, Math.Min(Math.Abs((int)ev.Value), 8) * Math.Clamp(turn.Repeat, 1, 10));
                    break;
                case Msg.KindButton when ev.Value == 1:
                    ButtonDown(id);
                    break;
                case Msg.KindButton when ev.Value == 2:
                    if (Find($"button:{id}:long", id) is { } lng) { _waiting.Remove(id); Run(lng); Let(id); }
                    break;
                case Msg.KindButton when ev.Value == 0:
                    ButtonUp(id);
                    break;
                case Msg.KindPot:
                    int v = ev.Value & 0xFF;                       // 0..127
                    if (_pot < 0) { _pot = v; break; }             // first report only sets the reference
                    while (Math.Abs(v - _pot) >= PotStep)
                    {
                        bool upward = v > _pot;
                        _pot += upward ? PotStep : -PotStep;
                        if (Find($"pot:{id}:{(upward ? "up" : "down")}") is { } p) Run(p, Math.Clamp(p.Repeat, 1, 10));
                    }
                    break;
            }
        }
    }

    private void ButtonDown(int id)
    {
        if (_taps.Remove(id, out var pending))             // second press in time: the double-press action
        {
            pending.Timer.Dispose();
            if (FindExact($"button:{id}:double") is { } dbl) { _down.Add(id); Run(dbl); Let(id); return; }
        }
        var press = Find($"button:{id}", id);
        bool waits = IsLayerKey(id) || FindExact($"button:{id}:long") is not null || FindExact($"button:{id}:double") is not null;
        _down.Add(id);
        _consumed.Remove(id);
        if (waits) _waiting[id] = press;                   // short, long, double or layer: known on release
        else if (press is not null) Run(press);
    }

    private void ButtonUp(int id)
    {
        _down.Remove(id);
        Let(id);
        bool used = _consumed.Remove(id);
        if (!_waiting.Remove(id, out var shortPress) || used) return;
        if (FindExact($"button:{id}:double") is null) { if (shortPress is not null) { Run(shortPress); Let(id); } return; }
        var tap = new Tap(shortPress);
        _taps[id] = tap;
        tap.Timer = new Timer(_ =>
        {
            lock (_held)
            {
                if (_disposed || !_taps.TryGetValue(id, out var t) || t != tap) return;
                _taps.Remove(id);
                t.Timer.Dispose();
                if (t.Short is not null) { Run(t.Short); Let(id); }
            }
        }, null, DoubleMs, Timeout.Infinite);
    }

    /// <summary>Let go of the keys a hold macro of this button keeps down.</summary>
    private void Let(int id)
    {
        if (_held.Remove(id, out var up)) Queue(up);
    }

    private void Run(MacroBinding b, int times = 1)
    {
        if (!MacroSyntax.TryParse(b.Action, out var m, out var error)) { Log?.Invoke($"macro '{b.Action}': {error}"); return; }
        if (m.Hold && MacroInput.Split(b.Input).Base.Split(':') is ["button", var id, ..])
        {
            _held[int.Parse(id)] = m.Release;
            Queue(m.Press);
        }
        else
        {
            IReadOnlyList<Step> once = m.Hold ? [.. m.Press, .. m.Release] : m.Press;
            for (int i = 0; i < times; i++) Queue(once);
        }
        Fired?.Invoke(b);
    }

    private void Queue(IReadOnlyList<Step> steps)
    {
        if (!_disposed && !_queue.TryAdd(steps)) Log?.Invoke("macro queue full: action dropped");
    }

    /// <summary>Let go of everything that is held (mode switched off, app closing).</summary>
    public void ReleaseAll()
    {
        lock (_held)
        {
            foreach (var up in _held.Values) Queue(up);
            _held.Clear(); _waiting.Clear(); _down.Clear(); _consumed.Clear(); _pot = -1;
            foreach (var t in _taps.Values) t.Timer.Dispose();
            _taps.Clear();
        }
    }

    private void Work()
    {
        foreach (var steps in _queue.GetConsumingEnumerable())
            foreach (var s in steps)
                try
                {
                    if (s.Kind == StepKind.Wait) Thread.Sleep(s.X);
                    else _sender.Send(s);
                }
                catch (Exception e) { Log?.Invoke($"macro send failed: {e.Message}"); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        ReleaseAll();
        _disposed = true;
        _queue.CompleteAdding();
        _worker.Join(3000);
    }
}
