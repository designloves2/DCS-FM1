using System.Net;
using System.Net.Sockets;

namespace DcsFm1.Core.DcsBios;

/// <summary>Commands: plain text "IDENT ARG\n" to UDP 127.0.0.1:7778 (DCS-BIOS).</summary>
public sealed class CommandSender : IDisposable
{
    public const string Host = "127.0.0.1";
    public const int Port = 7778;

    private readonly Socket _udp = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private bool _closed;
    public long SentCount { get; private set; }
    public long Failed { get; private set; }
    public Action<string>? Log { get; set; }

    public CommandSender(string host = Host, int port = Port) => _udp.Connect(new IPEndPoint(IPAddress.Parse(host), port));   // connected: no per-send address work

    /// <summary>Returns false (and counts it) on failure; never reports false success.</summary>
    public bool Send(byte[] datagram)
    {
        if (_closed) { Failed++; return false; }
        try
        {
            _udp.Send(datagram);
            SentCount++;
            return true;
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException)
        {
            Failed++;
            Log?.Invoke($"DCS-BIOS send failed: {e.Message}");
            return false;
        }
    }

    public void Dispose()
    {
        _closed = true;
        _udp.Dispose();
    }
}

/// <summary>
/// Receives the DCS-BIOS export stream (multicast 239.255.50.10:5010; SO_REUSEADDR so the UFC/DDI tools can
/// receive the same stream) on a background thread and feeds an <see cref="ExportDecoder"/> under <see cref="Lock"/>.
/// </summary>
public sealed class ExportReceiver : IDisposable
{
    public const string Group = "239.255.50.10";
    public const int ExportPort = 5010;

    private readonly ExportDecoder _decoder;
    private readonly string? _group;
    private readonly int _port;
    private Socket? _sock;
    private Thread? _thread;
    private volatile bool _stop;

    public object Lock { get; }
    public int BoundPort { get; private set; }
    public long Packets { get; private set; }
    public Action<Exception>? OnError { get; set; }

    public ExportReceiver(ExportDecoder decoder, object? @lock = null, int port = ExportPort, string? group = Group)
    {
        _decoder = decoder; _port = port; _group = group;
        Lock = @lock ?? new object();
    }

    public void Start()
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        s.Bind(new IPEndPoint(_group is null ? IPAddress.Loopback : IPAddress.Any, _port));
        if (_group is not null)
            s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
                              new MulticastOption(IPAddress.Parse(_group), IPAddress.Any));
        s.ReceiveTimeout = 200;
        s.ReceiveBufferSize = 1 << 20;                   // never drop a DCS-BIOS frame while the thread is busy
        BoundPort = ((IPEndPoint)s.LocalEndPoint!).Port;
        _sock = s;
        _stop = false;
        _thread = new Thread(Run) { IsBackground = true, Name = "dcsbios-rx", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    private void Run()
    {
        var buf = new byte[4096];
        while (!_stop)
        {
            int n;
            try { n = _sock!.Receive(buf); }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.TimedOut) { continue; }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                if (!_stop) OnError?.Invoke(e);
                return;
            }
            Packets++;
            lock (Lock) _decoder.Feed(buf.AsSpan(0, n));
        }
    }

    public void Stop()
    {
        _stop = true;
        _thread?.Join(2000);
        _thread = null;
        _sock?.Dispose();
        _sock = null;
    }

    public void Dispose() => Stop();
}
