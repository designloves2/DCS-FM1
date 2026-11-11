using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Threading;
using DcsFm1.Core;
using DcsFm1.Core.DcsBios;
using DcsFm1.Core.Simulation;

namespace DcsFm1.App;

/// <summary>
/// Latency benchmark of the real controller path with the real WPF app running (window shown, animations on).
/// An FM-1 knob event is raised on a non-UI thread (like a MIDI driver callback) and the time until the DCS-BIOS
/// command datagram arrives at a UDP listener is measured. Run: DcsFm1Mapper.exe --bench OUT.txt [--bench-load N] [--bench-n N]
/// </summary>
public static class Bench
{
    public static void Start(AppController ctl, LoopbackBackend lb, UdpClient listener, int exportPort, string outPath, int load, int n, Action quit)
    {
        var th = new Thread(() => Run(ctl, lb, listener, exportPort, outPath, load, n, quit)) { IsBackground = true, Name = "bench" };
        th.Start();
    }

    private static void Run(AppController ctl, LoopbackBackend lb, UdpClient listener, int exportPort, string outPath, int load, int n, Action quit)
    {
        var stop = false;
        var spinners = Enumerable.Range(0, load).Select(_ => new Thread(() => { double x = 1; while (!stop) x = Math.Sqrt(x + 1); }) { IsBackground = true }).ToList();
        try
        {
            // wait until the virtual FM-1 is online and RUN is active, then give DCS-BIOS a first frame ("synced")
            var sw0 = Stopwatch.StartNew();
            while (sw0.Elapsed.TotalSeconds < 15 && !(ctl.Runtime.Engine.Running && ctl.Devices().Any(d => d.State == "online"))) Thread.Sleep(20);
            using var tx = new UdpClient();
            byte[] frame = [0x55, 0x55, 0x55, 0x55, 0x00, 0x01, 0x02, 0x00, 0x00, 0x80];
            tx.Send(frame, frame.Length, new IPEndPoint(IPAddress.Loopback, exportPort));
            Thread.Sleep(300);
            foreach (var s in spinners) s.Start();
            Thread.Sleep(300);

            var arrival = new ManualResetEventSlim(false);
            long tArrive = 0;
            var rx = new Thread(() =>
            {
                var ep = new IPEndPoint(IPAddress.Any, 0);
                while (!stop)
                {
                    try { listener.Receive(ref ep); }
                    catch (SocketException) { if (stop) return; continue; }
                    catch (ObjectDisposedException) { return; }
                    tArrive = Stopwatch.GetTimestamp();
                    arrival.Set();
                }
            }) { IsBackground = true, Priority = ThreadPriority.Highest };
            rx.Start();

            var lat = new List<double>(n);
            int missed = 0;
            for (int i = 0; i < n; i++)
            {
                arrival.Reset();
                long t0 = Stopwatch.GetTimestamp();
                lb.Device.Turn(20, 1);                               // raised on this (non-UI) thread: like a driver callback
                if (arrival.Wait(500)) lat.Add((tArrive - t0) * 1000.0 / Stopwatch.Frequency);
                else missed++;
                Thread.Sleep(8 + (i % 7));                           // 8..14 ms between events: a fast knob turn
            }
            lat.Sort();
            double P(double q) => lat.Count == 0 ? double.NaN : lat[Math.Min(lat.Count - 1, (int)(q * lat.Count))];
            File.WriteAllText(outPath,
                $"events={n} delivered={lat.Count} missed={missed} spinning_threads={load}\n" +
                $"latency ms  min={lat.FirstOrDefault():F3}  p50={P(0.5):F3}  p90={P(0.9):F3}  p99={P(0.99):F3}  max={lat.LastOrDefault():F3}\n");
        }
        finally
        {
            stop = true;
            quit();
        }
    }
}
