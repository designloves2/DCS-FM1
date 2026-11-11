using System.Net;
using System.Net.Sockets;
using DcsFm1.Core.DcsBios;

namespace DcsFm1.Core.Simulation;

/// <summary>
/// A stand-in for DCS-BIOS (demo and tests): listens for commands on UDP, keeps the state of the controls that
/// have an integer output, and broadcasts it as an export stream. INC/DEC/TOGGLE, +N/-N and plain numbers are
/// understood. Port of the FakeDcsBios in demo.py.
/// </summary>
public sealed class FakeDcsBios : IDisposable
{
    private readonly Catalog _cat;
    private readonly UdpClient _rx = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly UdpClient _tx = new();
    private readonly IPEndPoint _exportTo;
    private readonly Dictionary<int, ushort> _words = [];

    public int CommandPort { get; }
    public string Last { get; private set; } = "";

    public FakeDcsBios(Catalog cat, int exportPort, string? initialKnob = null)
    {
        _cat = cat;
        _exportTo = new IPEndPoint(IPAddress.Loopback, exportPort);
        CommandPort = ((IPEndPoint)_rx.Client.LocalEndPoint!).Port;
        _rx.Client.Blocking = false;
        foreach (var c in cat.Controls)
            foreach (var o in c.Outputs.Where(o => o.Type == "integer")) _words.TryAdd(o.Address, 0);
        if (initialKnob is not null && cat.ById.TryGetValue(initialKnob, out var k) && k.Outputs.Count > 0)
            _words[k.Outputs[0].Address] = 32768;
    }

    /// <summary>Process the commands that arrived since the last call.</summary>
    public void Poll()
    {
        var buf = new byte[256];
        while (_rx.Client.Available > 0)
        {
            int n = _rx.Client.Receive(buf);
            string line = System.Text.Encoding.ASCII.GetString(buf, 0, n).Trim();
            Last = line;
            int sp = line.IndexOf(' ');
            if (sp < 0 || !_cat.ById.TryGetValue(line[..sp], out var c)) continue;
            var o = c.Outputs.FirstOrDefault(x => x.Type == "integer");
            if (o is null) continue;
            string arg = line[(sp + 1)..];
            int cur = (_words[o.Address] & o.Mask) >> o.ShiftBy, nv;
            if ((arg.StartsWith('+') || arg.StartsWith('-')) && int.TryParse(arg, out int delta)) nv = Math.Clamp(cur + delta, 0, o.MaxValue);
            else if (arg == "TOGGLE") nv = cur != 0 ? 0 : Math.Min(1, o.MaxValue);
            else if (arg is "INC" or "DEC") nv = Math.Clamp(cur + (arg == "INC" ? 1 : -1), 0, o.MaxValue);
            else if (int.TryParse(arg, out int abs)) nv = Math.Min(abs, o.MaxValue);
            else continue;
            _words[o.Address] = (ushort)((_words[o.Address] & ~o.Mask) | ((nv << o.ShiftBy) & o.Mask));
        }
    }

    /// <summary>Send one export frame (sync + every known word).</summary>
    public void Broadcast()
    {
        var o = new List<byte> { 0x55, 0x55, 0x55, 0x55 };
        foreach (var (addr, word) in _words)
        {
            o.Add((byte)addr); o.Add((byte)(addr >> 8)); o.Add(2); o.Add(0); o.Add((byte)word); o.Add((byte)(word >> 8));
        }
        for (int i = 0; i < o.Count; i += 1200)
        {
            var chunk = o.Skip(i).Take(1200).ToArray();
            _tx.Send(chunk, chunk.Length, _exportTo);
        }
    }

    public void Dispose()
    {
        _rx.Dispose();
        _tx.Dispose();
    }
}
