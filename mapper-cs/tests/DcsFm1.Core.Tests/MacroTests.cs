using DcsFm1.Core;
using DcsFm1.Core.Macros;
using DcsFm1.Core.Simulation;

namespace DcsFm1.Core.Tests;

public class MacroTests
{
    private sealed class Sink : IInputSender
    {
        public readonly List<Step> Steps = [];
        public void Send(Step step) { lock (Steps) Steps.Add(step); }
    }

    [Fact]
    public void SyntaxParsesChordsMouseAndHold()
    {
        Assert.True(MacroSyntax.TryParse("ctrl+shift+s", out var m, out _));
        Assert.Equal([StepKind.KeyDown, StepKind.KeyDown, StepKind.KeyDown, StepKind.KeyUp, StepKind.KeyUp, StepKind.KeyUp], m.Press.Select(s => s.Kind));
        Assert.True(MacroSyntax.TryParse("ctrl+click, wait 50, alt+scroll_up, move 3 -4, text a,b", out m, out _));
        Assert.Equal("a,b", m.Press[^1].Text);
        Assert.True(MacroSyntax.TryParse("hold shift", out m, out _));
        Assert.True(m.Hold);
        foreach (var bad in new[] { "", "ctrl+banana", "wait x", "hold scroll_up", "hold a, b" })
            Assert.False(MacroSyntax.TryParse(bad, out _, out _), bad);
    }

    [Fact]
    public void EngineFollowsAppAndAlwaysReleasesHeldKeys()
    {
        var sink = new Sink();
        var p = new MacroProfile
        {
            Apps =
            [
                new AppMacros { Process = "*", Bindings = [new MacroBinding { Input = "button:1", Action = "a" }, new MacroBinding { Input = "button:2", Action = "hold shift" }] },
                new AppMacros { Process = "paint", Bindings = [new MacroBinding { Input = "button:1", Action = "b" }] },
            ],
        };
        using (var e = new MacroEngine(sink, p))
        {
            e.OnInput(new InputEvent(1, Msg.KindButton, 1, 0));      // no app in front yet (the Mapper itself): nothing
            e.ForegroundApp = "paint";
            e.OnInput(new InputEvent(1, Msg.KindButton, 1, 1));      // app binding: b
            e.OnInput(new InputEvent(2, Msg.KindButton, 1, 2));      // falls back to "*": shift held
        }                                                            // dispose releases it
        Assert.Equal([new Step(StepKind.KeyDown, 0x42), new Step(StepKind.KeyUp, 0x42), new Step(StepKind.KeyDown, 0xA0), new Step(StepKind.KeyUp, 0xA0)], sink.Steps);
    }

    [Fact]
    public void ManualSwitchStopsDcsCommandsAndBack()
    {
        using var listener = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        listener.Client.ReceiveTimeout = 500;
        var midi = new LoopbackBackend([1, 2, 3, 4, 5, 6, 7, 8]);
        using var c = new AppController(multicast: false, cmdPort: ((System.Net.IPEndPoint)listener.Client.LocalEndPoint!).Port, exportPort: 0, midi: midi);
        c.ScanPorts();
        c.Pump();
        c.Runtime.Engine.AllowBeforeSync = true;
        c.Run();
        c.Assign("0102030405060708", "encoder", 20, "AMPCD_BRT_CTL");
        var sink = new Sink();
        using var mac = new MacroController(c, sink, null);
        mac.Profile.Apps[0].Bindings.Add(new MacroBinding { Input = "encoder:20:cw", Action = "scroll_up" });
        mac.SetForeground("paint");

        mac.SetMode(true);
        midi.Device.Turn(20, 1);
        c.Pump();
        var from = new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0);
        Assert.Throws<System.Net.Sockets.SocketException>(() => listener.Receive(ref from));   // nothing to DCS
        SpinWait.SpinUntil(() => { lock (sink.Steps) return sink.Steps.Count > 0; }, 2000);
        Assert.Equal(StepKind.Wheel, sink.Steps[0].Kind);

        mac.SetMode(false);
        midi.Device.Turn(20, 1);
        c.Pump();
        Assert.StartsWith("AMPCD_BRT_CTL +", System.Text.Encoding.ASCII.GetString(listener.Receive(ref from)));
    }
}
