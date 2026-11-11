using DcsFm1.Core;
using DcsFm1.Core.DcsBios;
using Xunit;

namespace DcsFm1.Core.Tests;

/// <summary>Port of tests/test_device.py and the runtime tests: sessions, supervision, heartbeat.</summary>
public class DeviceRuntimeTests
{
    private static readonly byte[] Uid1 = [.. Enumerable.Repeat((byte)1, 8)];

    private static (DeviceLink Link, VirtualFm1 Dev, List<InputEvent> Events) Pair(byte[]? uid = null)
    {
        var events = new List<InputEvent>();
        VirtualFm1 dev = null!;
        var link = new DeviceLink(b => dev.Feed(b), (_, e) => events.Add(e));
        dev = new VirtualFm1(b => link.Feed(b), uid ?? Uid1);
        return (link, dev, events);
    }

    [Fact]
    public void Handshake_Caps_Input_Display()
    {
        var (link, dev, ev) = Pair();
        dev.Boot();
        Assert.Equal("0101010101010101", link.Uid);
        Assert.Equal((ushort)1, dev.SessionId);
        Assert.Equal(49, link.Caps!.Inputs.Count);
        dev.Press(3);
        dev.Turn(20, -2);
        Assert.Equal([(3, 1), (20, -2)], ev.Select(e => ((int)e.InputId, (int)e.Value)).ToArray());
        link.Show(new DisplayUpdate(0, "ECS", "AUTO"));
        Assert.Equal("AUTO", dev.Display[0].Value);
    }

    [Fact]
    public void EventLoss_IsDetected_AlsoAcrossSequenceWraparound()
    {
        var (link, dev, _) = Pair();
        dev.Boot();
        typeof(VirtualFm1).GetProperty("Seq")!.SetValue(dev, (ushort)0xFFFE);
        dev.Press(1);
        dev.DropNextEvents = 2;
        dev.Release(1);
        dev.Press(1);
        dev.Release(1);
        Assert.Equal(2, link.LostEvents);
    }

    [Fact]
    public void EventsBeforeHello_AreIgnored_AndIncompatibleProtocolRejected()
    {
        var (link, dev, ev) = Pair();
        dev.Press(1);
        Assert.Empty(ev);
        link.Feed(Protocol.Encode(Msg.Hello, new Hello(9, 0, 0, 1, 1, 0, 1, 1, [.. Enumerable.Repeat((byte)1, 8)]).Encode()));
        Assert.Null(link.Hello);
    }

    [Fact]
    public void CorruptFrames_AreIgnoredAndCounted()
    {
        var (link, dev, ev) = Pair();
        dev.Boot();
        var bad = Protocol.Encode(Msg.InputEvent, new InputEvent(1, 0, 1, 5).Encode());
        bad[9] ^= 1;
        link.Feed(bad);
        Assert.Empty(ev);
        Assert.Equal(1, link.Parser.CrcErrors);
    }

    [Fact]
    public void Heartbeat_Ping_Goodbye()
    {
        var (link, dev, _) = Pair();
        dev.Boot();
        dev.Heartbeat(1234);
        Assert.Equal(1234u, link.LastHeartbeat!.UptimeMs);
        link.Send(Msg.Ping, [7, 0, 0, 0]);
        link.Feed(Protocol.Encode(Msg.Goodbye, [0]));
        Assert.True(link.Closed);
    }

    [Fact]
    public void TwoDevices_MixedRevisions_AreIndependent_AndPortOrderChangeIsRecorded()
    {
        var mgr = new DeviceManager();
        var evs = new List<(string?, int)>();
        byte[] a = [.. Enumerable.Repeat((byte)0xAA, 8)], b = [.. Enumerable.Repeat((byte)0xBB, 8)];
        var devs = new List<VirtualFm1>();
        var links = new List<DeviceLink>();
        for (int i = 0; i < 2; i++)
        {
            VirtualFm1 d = null!;
            var l = mgr.AddPort(i, x => d.Feed(x), (lk, e) => evs.Add((lk.Uid, e.InputId)));
            d = new VirtualFm1(x => l.Feed(x), i == 0 ? a : b, i == 0 ? 0x856014 : 0xB36014);
            devs.Add(d); links.Add(l);
            d.Boot();
        }
        devs[0].Press(1);
        devs[1].Press(2);
        Assert.Equal([("aaaaaaaaaaaaaaaa", 1), ("bbbbbbbbbbbbbbbb", 2)], evs.ToArray());
        Assert.NotEqual(links[0].SessionId, links[1].SessionId);
        Assert.Empty(mgr.SwapEvents);
        links[0].Feed(Protocol.Encode(Msg.Hello, new Hello(1, 0, 0, 1, 1, 0, 22, 1, b).Encode()));   // device B now on port 0
        Assert.Equal(["bbbbbbbbbbbbbbbb"], mgr.SwapEvents);
    }

    // ---- runtime supervision --------------------------------------------------------------------------------------

    private sealed class Rig
    {
        public double T;
        public readonly List<string> Sent = [];
        public readonly Runtime Rt;
        public readonly List<VirtualFm1> Devs = [];
        public readonly List<DeviceLink> Links = [];
        private const string Uid = "0101010101010101";

        public Rig(int n = 1)
        {
            var cat = new Catalog("T");
            cat.Add(new Control
            {
                Identifier = "PB", Category = "C", ControlType = "pb", Description = "push",
                Inputs = [new InputSpec("set_state", "", 1)],
            });
            var prof = new Profile
            {
                ProfileName = "T",
                Devices = [new DeviceProfile { DeviceId = Uid, Alias = "A", Mappings = [new Mapping
                {
                    MappingId = "m", InputType = "button", InputId = 1, ControlId = "PB",
                    Press = new ActionDef("PRESS"), Release = new ActionDef("RELEASE"), LongPress = new ActionDef("SET", 1, 1),
                    Display = new DisplayCfg { Enabled = false },
                }] }],
            };
            Rt = new Runtime(prof, cat, b => { Sent.Add(System.Text.Encoding.ASCII.GetString(b)); return true; }, new ExportDecoder(),
                             clock: () => T, linkTimeoutS: 3.0);
            Rt.Engine.AllowBeforeSync = true;
            for (int i = 0; i < n; i++)
            {
                VirtualFm1 d = null!;
                var l = Rt.AddPort(i, x => d.Feed(x));
                d = new VirtualFm1(x => l.Feed(x), Enumerable.Repeat((byte)1, 8).ToArray());
                d.Clock = () => T;
                d.Boot();
                Devs.Add(d); Links.Add(l);
            }
        }
    }

    [Fact]
    public void SilentDevice_GoesOffline_AndFirstInputAfterSilenceIsNotLost()
    {
        var r = new Rig();
        Assert.Empty(r.Rt.Run());
        r.Devs[0].Press(1);
        Assert.Equal(["PB 1\n"], r.Sent);
        r.T = 5.0;
        Assert.Equal(["A: offline (no signal)"], r.Rt.CheckConnections());
        r.Devs[0].Press(1);                                       // a frame arrives: back online at once, input kept
        Assert.Equal("PB 1\n", r.Sent[^1]);
        Assert.Equal(2, r.Sent.Count);
        Assert.Empty(r.Rt.CheckConnections());
        r.Devs[0].Release(1);
        Assert.Equal("PB 0\n", r.Sent[^1]);
    }

    [Fact]
    public void Heartbeat_KeepsAnIdleDeviceOnline()
    {
        var r = new Rig();
        Assert.Empty(r.Rt.Run());
        for (int sec = 1; sec <= 11; sec++)
        {
            r.T = sec;
            r.Devs[0].TickHeartbeat(r.T);
            Assert.Empty(r.Rt.CheckConnections());
        }
        Assert.Equal(11000u, r.Links[0].LastHeartbeat!.UptimeMs);
    }

    [Fact]
    public void LongPress_And_DuplicateUid_Conflict()
    {
        var r = new Rig();
        r.Rt.Run();
        r.Devs[0].Event(1, Msg.KindButton, 2);
        Assert.Equal(["PB 1\n"], r.Sent);

        var c = new Rig(2);
        Assert.Empty(c.Rt.Run());
        Assert.Equal(["A: offline (identity conflict)"], c.Rt.CheckConnections());
        c.Devs[0].Press(1);
        c.Devs[1].Press(1);
        Assert.Empty(c.Sent);
        Assert.Contains("0101010101010101", c.Rt.Conflicts);
        c.Links[1].Closed = true;                                  // one unplugged: conflict resolved
        Assert.Equal(["A: back online"], c.Rt.CheckConnections());
    }

    [Fact]
    public void RunIsRefused_WhenTheDeviceIsMissing_AndStopBlocksInput()
    {
        var r = new Rig();
        r.Links[0].Closed = true;
        Assert.NotEmpty(r.Rt.Run());
        r.Links[0].Closed = false;
        Assert.Empty(r.Rt.Run());
        r.Rt.Stop();
        Assert.Equal("STOP", r.Devs[0].Display[0].Label);
        r.Devs[0].Press(1);
        Assert.Empty(r.Sent);
    }
}
