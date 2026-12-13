using DcsFm1.Core;
using DcsFm1.Core.DcsBios;
using Xunit;

namespace DcsFm1.Core.Tests;

public class ControllerTests
{
    private sealed class FakePort(string name, VirtualFm1 dev) : IMidiPort
    {
        public string Name { get; } = name;
        public event Action<byte[]>? BytesReceived;
        public bool Disposed;
        public bool Faulted { get; set; }
        public readonly List<byte[]> Sent = [];
        public void Raise(byte[] b) => BytesReceived?.Invoke(b);
        public void Send(byte[] d) { Sent.Add(d); dev.Feed(d); }
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeBackend : IMidiBackend
    {
        public List<(int, string)> Ins = [], Outs = [];
        public List<FakePort> Opened = [];
        public Func<int, FakePort>? Make;
        public IReadOnlyList<(int Index, string Name)> Inputs() => Ins;
        public IReadOnlyList<(int Index, string Name)> Outputs() => Outs;
        public IMidiPort Open(int i, int o, string name) { var p = Make!(i); Opened.Add(p); return p; }
    }

    [Theory]
    [InlineData("FM-1", "FM-1")]
    [InlineData("2- FM-1", "FM-1")]
    [InlineData("FM-1 MIDI 1", "FM-1 MIDI")]
    [InlineData("SMC-Mixer-bt 0", "SMC-Mixer-bt")]
    [InlineData("Microsoft GS Wavetable Synth", "Microsoft GS Wavetable Synth")]
    public void StripIndex_RemovesWinMmNumbering(string name, string want) => Assert.Equal(want, MidiPairing.StripIndex(name));

    [Fact]
    public void Pairing_TwoIdenticalUnitsPairInOrder_OthersIgnored()
    {
        var ins = new List<(int, string)> { (0, "Loopback"), (1, "FM-1"), (2, "2- FM-1") };
        var outs = new List<(int, string)> { (0, "Microsoft GS Wavetable Synth"), (1, "FM-1"), (2, "2- FM-1") };
        Assert.Equal([(1, 1, "FM-1"), (2, 2, "2- FM-1")], MidiPairing.Pair(ins, outs).ToArray());
        Assert.Empty(MidiPairing.Pair([(0, "FM-1")], [(0, "Other")]));
    }

    private static (AppController Ctl, FakeBackend Be, List<VirtualFm1> Devs) Rig(int units = 1)
    {
        var be = new FakeBackend();
        var devs = new List<VirtualFm1>();
        AppController ctl = null!;
        for (int u = 0; u < units; u++)
        {
            be.Ins.Add((u, u == 0 ? "FM-1" : $"{u + 1}- FM-1"));
            be.Outs.Add((u, u == 0 ? "FM-1" : $"{u + 1}- FM-1"));
        }
        be.Make = i =>
        {
            VirtualFm1 d = null!;
            FakePort port = null!;
            d = new VirtualFm1(b => port.Raise(b), [.. Enumerable.Repeat((byte)(0x20 + i), 8)]);
            port = new FakePort(be.Ins[i].Item2, d);
            devs.Add(d);
            return port;
        };
        ctl = new AppController(multicast: false, cmdPort: 7788, exportPort: 0, midi: be);
        return (ctl, be, devs);
    }

    [Fact]
    public void Scan_OpensPorts_SendsHelloRequest_AndRegistersDevicesOnPump()
    {
        var (ctl, be, devs) = Rig(2);
        using (ctl)
        {
            Assert.Equal(2, ctl.ScanPorts());
            // the device answers the HELLO request: its bytes arrive on a "driver thread" and are pumped on this one
            Assert.Equal(0, ctl.Devices().Count);
            Assert.True(ctl.Pump() > 0);
            ctl.Pump();
            Assert.Equal(["online", "online"], ctl.Devices().Select(d => d.State).ToArray());
            Assert.Equal(["2020202020202020", "2121212121212121"], ctl.Devices().Select(d => d.Uid).ToArray());
            Assert.All(ctl.Devices(), d => Assert.StartsWith("FM-1 ", d.Alias));
            ctl.ReleasePorts();
            Assert.All(be.Opened, p => Assert.True(p.Disposed));
            Assert.Empty(ctl.Runtime.Devices.Links);
        }
    }

    [Fact]
    public void Learn_Assign_Run_SaveLoad()
    {
        var (ctl, _, devs) = Rig();
        using (ctl)
        {
            if (!ctl.Catalog.ById.ContainsKey("AMPCD_BRT_CTL")) return;           // DCS-BIOS not installed here
            ctl.ScanPorts();
            ctl.Pump(); ctl.Pump();
            string uid = ctl.Devices()[0].Uid;
            ctl.StartLearn(uid);
            devs[0].Release(3); ctl.Pump();
            Assert.Null(ctl.PendingLearn);                                          // a release is not learned
            devs[0].Turn(22, 1); ctl.Pump();
            Assert.Equal((uid, "encoder", 22), ctl.PendingLearn);
            var mp = ctl.Assign(uid, "encoder", 22, "AMPCD_BRT_CTL");
            Assert.Equal("INC", mp.Clockwise!.Action);
            Assert.Equal(0, mp.Display.Page);
            ctl.Assign(uid, "encoder", 22, "AMPCD_BRT_CTL");                       // same input again replaces, keeps the page
            Assert.Single(ctl.DeviceProfile(uid)!.Mappings);
            Assert.Empty(ctl.Run());
            ctl.Stop();

            string path = Path.Combine(Path.GetTempPath(), $"dcsfm1-{Guid.NewGuid():N}.json");
            try
            {
                ctl.SaveProfile(path);
                ctl.DeviceProfile(uid)!.Mappings.Clear();
                ctl.LoadProfile(path);
                Assert.Single(ctl.DeviceProfile(uid)!.Mappings);
            }
            finally { File.Delete(path); }
        }
    }
}

public class ControllerUpkeepTests
{
    [Fact]
    public void ProfileSavesAndReloads()
    {
        string path = Path.Combine(Path.GetTempPath(), $"fm1prof_{Guid.NewGuid():N}.json");
        try
        {
            using (var c = new AppController(multicast: false, cmdPort: 1, exportPort: 0))
            {
                c.ProfilePath = path;
                c.Profile.ProfileName = "mine";
                Assert.True(c.SaveProfileIfChanged());
                Assert.False(c.SaveProfileIfChanged());       // unchanged: no rewrite
            }
            using var d = new AppController(multicast: false, cmdPort: 1, exportPort: 0) { ProfilePath = path };
            Assert.True(d.LoadSavedProfile());
            Assert.Equal("mine", d.Profile.ProfileName);
        }
        finally { File.Delete(path); }
    }
}

public class AssignWhileRunningTests
{
    [Fact]
    public void MappingAddedAfterRunWorksAtOnce()
    {
        using var listener = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        listener.Client.ReceiveTimeout = 2000;
        var midi = new DcsFm1.Core.Simulation.LoopbackBackend([1, 2, 3, 4, 5, 6, 7, 8]);
        using var c = new AppController(multicast: false, cmdPort: ((System.Net.IPEndPoint)listener.Client.LocalEndPoint!).Port, exportPort: 0, midi: midi);
        c.ScanPorts();
        c.Pump();
        c.Runtime.Engine.AllowBeforeSync = true;
        Assert.Empty(c.Run());
        c.Assign("0102030405060708", "encoder", 20, "AMPCD_BRT_CTL");
        midi.Device.Turn(20, 1);
        c.Pump();
        var from = new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0);
        Assert.StartsWith("AMPCD_BRT_CTL +", System.Text.Encoding.ASCII.GetString(listener.Receive(ref from)));
    }
}
