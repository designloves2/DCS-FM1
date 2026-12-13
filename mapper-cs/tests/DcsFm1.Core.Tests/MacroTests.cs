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
        foreach (var good in new[] { "shift+rclick", "win+d", "ctrl+alt+delete", "lock", "ctrl+shift+esc" })
            Assert.True(MacroSyntax.TryParse(good, out _, out _), good);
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

public class MacroRecorderTests
{
    [Fact]
    public void RecordsChordsClicksWaitsAndRoundTrips()
    {
        var r = new MacroRecorder { RecordPositions = true };
        r.Key(0xA2, true, 0); r.Key(0x53, true, 10); r.Key(0x53, true, 40); r.Key(0x53, false, 60); r.Key(0xA2, false, 70);
        r.Key(0x5B, true, 1000); r.Key(0x5B, false, 1010);                    // Win alone
        r.Key(0xA0, true, 1100); r.Click(0, 5, 6, 1150); r.Key(0xA0, false, 1200);
        r.Wheel(false, 1250);
        r.Key(0xE2, true, 1300);                                              // a key without a name
        Assert.Equal("ctrl+s, wait 1000, win, moveto 5 6, shift+click, scroll_down, vk226", r.Text);
        Assert.True(MacroSyntax.TryParse(r.Text, out var m, out var error), error);
        Assert.Contains(m.Press, s => s.Kind == StepKind.MoveTo && s.X == 5 && s.Y == 6);
    }
}

public class MacroTriggerTests
{
    private sealed class Sink : IInputSender
    {
        public readonly List<Step> Steps = [];
        public void Send(Step step) { lock (Steps) Steps.Add(step); }
        public string Keys() { lock (Steps) return string.Concat(Steps.Where(s => s.Kind == StepKind.KeyDown).Select(s => (char)s.Code)); }
    }

    private static InputEvent Btn(int id, int v) => new((byte)id, Msg.KindButton, (sbyte)v, 0);

    [Fact]
    public void LayerLongAndDoubleDoNotAlsoFireTheShortAction()
    {
        var sink = new Sink();
        var p = new MacroProfile
        {
            Apps = [new AppMacros { Bindings =
            [
                new() { Input = "button:1", Action = "a" }, new() { Input = "button:1:long", Action = "b" },
                new() { Input = "button:2", Action = "c" }, new() { Input = "button:2:double", Action = "d" },
                new() { Input = "button:3", Action = "e" }, new() { Input = "button:4@button:3", Action = "f" },
            ] }],
        };
        using var e = new MacroEngine(sink, p) { ForegroundApp = "x" };
        e.OnInput(Btn(1, 1)); e.OnInput(Btn(1, 0));                                   // short: A
        e.OnInput(Btn(1, 1)); e.OnInput(Btn(1, 2)); e.OnInput(Btn(1, 0));             // long: B only
        e.OnInput(Btn(2, 1)); e.OnInput(Btn(2, 0)); e.OnInput(Btn(2, 1)); e.OnInput(Btn(2, 0));   // double: D only
        e.OnInput(Btn(3, 1)); e.OnInput(Btn(4, 1)); e.OnInput(Btn(4, 0)); e.OnInput(Btn(3, 0));   // layer: F only
        SpinWait.SpinUntil(() => sink.Keys().Length >= 4, 2000);
        e.OnInput(Btn(2, 1)); e.OnInput(Btn(2, 0));                                   // single tap: C after the wait
        SpinWait.SpinUntil(() => sink.Keys().Length >= 5, 3000);
        Assert.Equal("ABDFC", sink.Keys());
    }

    [Fact]
    public void KnobSpeedRepeatsTheAction()
    {
        var sink = new Sink();
        var p = new MacroProfile { Apps = [new AppMacros { Bindings = [new() { Input = "encoder:20:cw", Action = "a", Repeat = 3 }] }] };
        using var e = new MacroEngine(sink, p) { ForegroundApp = "x" };
        e.OnInput(new InputEvent(20, Msg.KindEncoder, 2, 0));
        SpinWait.SpinUntil(() => sink.Keys().Length >= 6, 2000);
        Assert.Equal("AAAAAA", sink.Keys());
    }

    [Fact]
    public void MasterPotIsTheSystemVolume()
    {
        var sink = new Sink();
        using var e = new MacroEngine(sink, new MacroProfile());
        e.OnInput(new InputEvent(30, Msg.KindPot, 127, 0));
        e.OnInput(new InputEvent(30, Msg.KindPot, 0, 0));
        SpinWait.SpinUntil(() => sink.Steps.Count >= 2, 2000);
        Assert.Equal([100, 0], sink.Steps.Select(s => s.X));
    }

    [Fact]
    public void NewActionsParse()
    {
        foreach (var a in new[] { "brightness_up", "brightness_down", "volup", "ctrl+z x3", "down shift, click, up shift", "drag 100 -5", "back", "open C:\\a, b.exe" })
            Assert.True(MacroSyntax.TryParse(a, out _, out var err), a + " " + err);
        Assert.True(MacroSyntax.TryParse("a x3", out var m, out _));
        Assert.Equal(6, m.Press.Count);
        Assert.Equal("BTN 3+SELECT Right Turn", MacroInput.Describe("encoder:20:cw@button:3"));
    }
}

public class MacroRecorderMouseTests
{
    [Fact]
    public void SideButtonsAndTiltAreRecorded()
    {
        var r = new MacroRecorder { RecordWaits = false };
        r.Click(3, 0, 0, 0); r.Click(4, 0, 0, 1); r.Tilt(true, 2); r.Key(0xA0, true, 3); r.Click(1, 0, 0, 4);
        Assert.Equal("back, forward, scroll_right, shift+rclick", r.Text);
    }
}

public class SettingsBundleTests
{
    private sealed class Quiet : IInputSender { public void Send(Step step) { } }

    [Fact]
    public void ExportThenImportRestoresMacros_AndRefusesOtherFiles()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        try
        {
            using var ctl = new AppController(multicast: false, exportPort: 0);
            using var mac = new MacroController(ctl, new Quiet(), null);
            mac.Profile.Apps[0].Bindings.Add(new() { Input = "button:1", Action = "ctrl+s", Repeat = 3 });
            SettingsBundle.Export(ctl, mac, path);
            mac.Profile.Apps[0].Bindings.Clear();
            SettingsBundle.Import(ctl, mac, path);
            Assert.Equal(("ctrl+s", 3), (mac.Profile.Apps[0].Bindings[0].Action, mac.Profile.Apps[0].Bindings[0].Repeat));
            File.WriteAllText(path, "{}");
            Assert.Throws<FormatException>(() => SettingsBundle.Import(ctl, mac, path));
            Assert.Single(mac.Profile.Apps[0].Bindings);
        }
        finally { File.Delete(path); }
    }
}
