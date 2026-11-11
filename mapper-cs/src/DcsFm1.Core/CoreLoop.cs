using System.Diagnostics;

namespace DcsFm1.Core;

/// <summary>
/// The real-time thread. FM-1 input -> engine -> DCS-BIOS command must never wait for the UI, a timer tick or a
/// garbage-collected UI frame, so it runs here: the thread sleeps on a semaphore and is woken the moment the MIDI
/// driver queues bytes (no polling), processes them at once, then goes back to sleep. Periodic work
/// (display refresh and pot flush every 10 ms, connection supervision and housekeeping every second) shares the
/// thread but never delays input: input is drained first on every wake-up.
/// </summary>
public sealed class CoreLoop : IDisposable
{
    public const double TickSeconds = 0.010, SlowSeconds = 1.0;

    private readonly AppController _c;
    private readonly Thread _t;
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private volatile bool _stop;

    public long Wakeups { get; private set; }
    public long Errors { get; private set; }

    public CoreLoop(AppController c)
    {
        _c = c;
        _c.InputQueued += Signal;
        _t = new Thread(Run) { IsBackground = true, Name = "dcsfm1-core", Priority = ThreadPriority.AboveNormal };
        _t.Start();
    }

    public void Signal()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    private void Run()
    {
        var sw = Stopwatch.StartNew();
        double nextTick = TickSeconds, nextSlow = SlowSeconds;
        while (!_stop)
        {
            double wait = Math.Min(nextTick, nextSlow) - sw.Elapsed.TotalSeconds;
            _wake.Wait(wait <= 0 ? 0 : (int)Math.Ceiling(wait * 1000));
            Wakeups++;
            try
            {
                _c.ProcessInput();                                      // first: FM-1 events -> DCS-BIOS commands
                double now = sw.Elapsed.TotalSeconds;
                if (now >= nextTick)
                {
                    _c.Runtime.Tick();                                  // display refresh + pot flush
                    nextTick = now + TickSeconds;
                }
                if (now >= nextSlow)
                {
                    foreach (var s in _c.Runtime.CheckConnections()) _c.Note(s);
                    _c.Maintain();
                    nextSlow = now + SlowSeconds;
                }
            }
            catch (Exception e)                                         // never let one bad frame kill the loop
            {
                Errors++;
                _c.Note($"core loop error: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    public void Dispose()
    {
        _stop = true;
        _c.InputQueued -= Signal;
        _wake.Release();
        _t.Join(2000);
    }
}
