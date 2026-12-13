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
    private readonly Dictionary<int, MacroBinding?> _longPending = [];  // button id -> short action waiting for release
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

    private MacroBinding? Find(string input) =>
        ForegroundApp is null ? null : Profile.For(ForegroundApp)?.Bindings.FirstOrDefault(b => b.Input == input && b.Action.Trim().Length > 0)
        ?? Profile.Apps.FirstOrDefault(a => a.Process == "*")?.Bindings.FirstOrDefault(b => b.Input == input && b.Action.Trim().Length > 0);

    public void OnInput(InputEvent ev)
    {
        lock (_held)
        {
            int id = ev.InputId;
            switch (ev.Kind)
            {
                case Msg.KindEncoder:
                    var turn = Find($"encoder:{id}:{(ev.Value > 0 ? "cw" : "ccw")}");
                    for (int i = 0; turn is not null && i < Math.Min(Math.Abs((int)ev.Value), 8); i++) Run(turn);
                    break;
                case Msg.KindButton when ev.Value == 1:
                    var press = Find($"button:{id}");
                    if (Find($"button:{id}:long") is not null) _longPending[id] = press;   // decide on release / long
                    else if (press is not null) Run(press);
                    break;
                case Msg.KindButton when ev.Value == 2:
                    if (Find($"button:{id}:long") is { } lng) { _longPending.Remove(id); Run(lng); }
                    break;
                case Msg.KindButton when ev.Value == 0:
                    if (_held.Remove(id, out var up)) Queue(up);
                    if (_longPending.Remove(id, out var shortPress) && shortPress is not null)
                    {
                        Run(shortPress);
                        if (_held.Remove(id, out var up2)) Queue(up2);
                    }
                    break;
                case Msg.KindPot:
                    int v = ev.Value & 0xFF;                       // 0..127
                    if (_pot < 0) { _pot = v; break; }             // first report only sets the reference
                    while (Math.Abs(v - _pot) >= PotStep)
                    {
                        bool upward = v > _pot;
                        _pot += upward ? PotStep : -PotStep;
                        if (Find($"pot:{id}:{(upward ? "up" : "down")}") is { } p) Run(p);
                    }
                    break;
            }
        }
    }

    private void Run(MacroBinding b)
    {
        if (!MacroSyntax.TryParse(b.Action, out var m, out var error)) { Log?.Invoke($"macro '{b.Action}': {error}"); return; }
        if (m.Hold && b.Input.Split(':') is ["button", var id])
        {
            _held[int.Parse(id)] = m.Release;
            Queue(m.Press);
        }
        else Queue(m.Hold ? [.. m.Press, .. m.Release] : m.Press);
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
            _held.Clear(); _longPending.Clear(); _pot = -1;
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
