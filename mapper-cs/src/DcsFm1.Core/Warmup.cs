using System.Net;
using System.Net.Sockets;
using DcsFm1.Core.DcsBios;

namespace DcsFm1.Core;

/// <summary>
/// The first execution of a code path pays the JIT compiler (milliseconds). Run the whole hot path once at start-up
/// on throw-away objects (frames, engine, command build, UDP send) so the first real FM-1 event is as fast as the
/// thousandth.
/// </summary>
public static class Warmup
{
    public static void Run()
    {
        var cat = new Catalog("warmup");
        cat.Add(new Control
        {
            Identifier = "W_KNOB", Category = "w", ControlType = "dial", Description = "warmup",
            Inputs = [new InputSpec("set_state", "", 65535), new InputSpec("variable_step", "", 65535, 3200), new InputSpec("action", "", null, null, "TOGGLE")],
            Outputs = [new OutputSpec(0x100, 0xFFFF, 0, 65535, "integer")],
        });
        var prof = new Profile();
        prof.Devices.Add(new DeviceProfile
        {
            DeviceId = "0000000000000000", Alias = "w",
            Mappings =
            [
                new Mapping { MappingId = "e", InputType = "encoder", InputId = 20, ControlId = "W_KNOB", Clockwise = new ActionDef("INC"), Counterclockwise = new ActionDef("DEC") },
                new Mapping { MappingId = "b", InputType = "button", InputId = 1, ControlId = "W_KNOB", Press = new ActionDef("TOGGLE"), Display = new DisplayCfg { Page = 1 } },
                new Mapping { MappingId = "p", InputType = "pot", InputId = 30, ControlId = "W_KNOB", Display = new DisplayCfg { Page = 2 } },
            ],
        });
        using var sink = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var sender = new CommandSender(port: ((IPEndPoint)sink.Client.LocalEndPoint!).Port);
        var dec = new ExportDecoder();
        var rt = new Runtime(prof, cat, sender.Send, dec, new object(), clock: () => Environment.TickCount64 / 1000.0);
        rt.Engine.AllowBeforeSync = true;
        VirtualFm1 dev = null!;
        var link = rt.AddPort(0, b => dev.Feed(b));
        dev = new VirtualFm1(b => link.Feed(b), new byte[8]);
        dev.Boot();
        dec.Feed([0x55, 0x55, 0x55, 0x55, 0x00, 0x01, 0x02, 0x00, 0x00, 0x80]);
        rt.Run();
        for (int i = 0; i < 20; i++)
        {
            dev.Turn(20, i % 2 == 0 ? 1 : -1);
            dev.Press(1); dev.Release(1);
            dev.SetPot(i * 6);
            rt.Tick();
        }
        rt.CheckConnections();
        rt.Stop();
        _ = Protocol.Decode(Protocol.Encode(Msg.DisplayUpdate, new DisplayUpdate(0, "W", "1", "%", 0, 1, 128, 0).Encode()));
    }
}
