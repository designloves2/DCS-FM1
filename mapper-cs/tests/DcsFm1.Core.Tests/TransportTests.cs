using System.Net;
using System.Net.Sockets;
using DcsFm1.Core.DcsBios;
using Xunit;

namespace DcsFm1.Core.Tests;

public class TransportTests
{
    [Fact]
    public void Sender_ReachesAListener_AndFailureIsCounted()
    {
        using var rx = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        rx.Client.ReceiveTimeout = 2000;
        int port = ((IPEndPoint)rx.Client.LocalEndPoint!).Port;
        var s = new CommandSender(port: port);
        Assert.True(s.Send("KNOB 5\n"u8.ToArray()));
        var from = new IPEndPoint(IPAddress.Any, 0);
        Assert.Equal("KNOB 5\n"u8.ToArray(), rx.Receive(ref from));
        s.Dispose();
        Assert.False(s.Send("x"u8.ToArray()));
        Assert.Equal(1, s.Failed);
    }

    [Fact]
    public void Receiver_DecodesAStreamSentOverUdp_AndStopsCleanly()
    {
        var dec = new ExportDecoder();
        using var r = new ExportReceiver(dec, port: 0, group: null);
        r.Start();
        using var tx = new UdpClient();
        byte[] pkt = [0x55, 0x55, 0x55, 0x55, 0x40, 0x00, 0x02, 0x00, 0x34, 0x12];
        tx.Send(pkt, pkt.Length, new IPEndPoint(IPAddress.Loopback, r.BoundPort));
        var o = new OutputSpec(0x40, 0xFFFF, 0, 65535, "integer");
        bool ok = false;
        for (int i = 0; i < 100 && !ok; i++)
        {
            lock (r.Lock) ok = dec.Frames > 0;
            if (!ok) Thread.Sleep(20);
        }
        Assert.True(ok);
        lock (r.Lock) Assert.Equal(0x1234, dec.ReadInt(o));
        r.Stop();
    }
}
