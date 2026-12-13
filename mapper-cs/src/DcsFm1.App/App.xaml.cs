using System.Windows;
using System.Windows.Threading;
using DcsFm1.Core;
using DcsFm1.Core.DcsBios;
using DcsFm1.Core.Simulation;

namespace DcsFm1.App;

public partial class App : Application
{
    private Mutex? _single;
    private EventWaitHandle? _showEvent;
    private DispatcherTimer? _ui;
    [System.Runtime.InteropServices.DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [System.Runtime.InteropServices.DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);

    public AppController Ctl { get; private set; } = null!;
    public TrayHost Tray { get; private set; } = null!;
    public MainWindow MainWin { get; private set; } = null!;
    public Core.Macros.MacroController Macros { get; private set; } = null!;
    private DispatcherTimer? _foreground;
    public bool Quitting { get; private set; }
    public VirtualFm1? VDev { get; private set; }
    public VirtualPanelWindow? PanelWin { get; private set; }
    public const string VirtualUid = "a1b2c3d4e5f60718";
    private FakeDcsBios? _fakeBios;
    private DispatcherTimer? _biosTimer;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        timeBeginPeriod(1);                                       // 1 ms timer resolution for the whole process
        Core.Warmup.Run();                                        // pre-JIT the hot path
        // one Mapper per user: a second start just brings the first one to the front
        _single = new Mutex(true, @"Local\DcsFm1Mapper", out bool first);
        if (!first)
        {
            try { EventWaitHandle.OpenExisting(@"Local\DcsFm1MapperShow").Set(); } catch (WaitHandleCannotBeOpenedException) { }
            Shutdown();
            return;
        }
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\DcsFm1MapperShow");
        new Thread(() => { while (_showEvent.WaitOne()) Dispatcher.BeginInvoke(ShowMain); }) { IsBackground = true }.Start();

        bool bench = e.Args.Contains("--bench", StringComparer.OrdinalIgnoreCase);
        bool demo = e.Args.Contains("--demo", StringComparer.OrdinalIgnoreCase);
        System.Net.Sockets.UdpClient? benchListener = null;
        Core.Simulation.LoopbackBackend? loopback = null;
        int benchExport = 0;
        if (bench)
        {
            using (var probe = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0)))
                benchExport = ((System.Net.IPEndPoint)probe.Client.LocalEndPoint!).Port;
            benchListener = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
            loopback = new Core.Simulation.LoopbackBackend(Convert.FromHexString(VirtualUid));
            Ctl = new AppController(multicast: false, cmdPort: ((System.Net.IPEndPoint)benchListener.Client.LocalEndPoint!).Port, exportPort: benchExport, midi: loopback);
        }
        else
                if (demo)
        {
            int exportPort;
            using (var probe = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0)))
                exportPort = ((System.Net.IPEndPoint)probe.Client.LocalEndPoint!).Port;
            var cat = Catalog.LoadModule(AppController.Module);
            _fakeBios = new FakeDcsBios(cat, exportPort, "AMPCD_BRT_CTL");
            Ctl = new AppController(multicast: false, cmdPort: _fakeBios.CommandPort, exportPort: exportPort);
            _biosTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            _biosTimer.Tick += (_, _) => { _fakeBios.Poll(); _fakeBios.Broadcast(); };
            _biosTimer.Start();
        }
        else Ctl = new AppController(midi: new NAudioBackend());
        if (!bench && !demo)                                      // real use: keep mappings between sessions, start RUN by itself
        {
            string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DCS-FM1");
            Ctl.ProfilePath = System.IO.Path.Combine(dir, "profile.json");
            Ctl.AutoRun = true;
            Ctl.LoadSavedProfile();
            string logs = System.IO.Path.Combine(dir, "logs");
            System.IO.Directory.CreateDirectory(logs);
            string log = System.IO.Path.Combine(logs, "error.log");
            void Log(string m) { try { System.IO.File.AppendAllText(log, $"{DateTime.Now:s} {m}{Environment.NewLine}"); } catch { } }
            DispatcherUnhandledException += (_, ev) => { Log(ev.Exception.ToString()); ev.Handled = true; };
            AppDomain.CurrentDomain.UnhandledException += (_, ev) => Log(ev.ExceptionObject.ToString() ?? "unhandled");
        }
        Ctl.StartDcsBios();
        string? macroFile = bench || demo ? null
            : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DCS-FM1", "macros.json");
        VolumeOsd? osd = null;
        var input = new WinInput { VolumeSet = v => Dispatcher.BeginInvoke(() => (osd ??= new VolumeOsd()).ShowVolume(v)) };
        Macros = new Core.Macros.MacroController(Ctl, input, macroFile);
        if (!bench && !demo && !Ctl.HasDcsBios) Macros.SetMode(true);      // no DCS-BIOS: only Macro mode works
        Tray = new TrayHost();
        Tray.ShowMode(Macros.MacroMode);
        Tray.MacroModeRequested += macro =>
        {
            if (!macro && !Ctl.HasDcsBios) { ShowMain(); MainWin.ShowDcsBiosGuide(); }
            else Macros.SetMode(macro);
        };
        Macros.ModeChanged += () => Dispatcher.BeginInvoke(() => Tray.ShowMode(Macros.MacroMode));
        _foreground = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        int beat = 0;
        _foreground.Tick += (_, _) =>
        {
            Macros.SetForeground(WinInput.ForegroundApp());      // macro bindings follow the app in front
            if (++beat % 5 == 0) Macros.Paint();
        };
        _foreground.Start();
        MainWin = new MainWindow(Ctl);
        Tray.OpenRequested += ShowMain;
        Tray.RunRequested += () => { Ctl.Run(); UpdateTray(); };
        Tray.StopRequested += () => { Ctl.Stop(); UpdateTray(); };
        Tray.FirmwareRequested += () => { ShowMain(); MainWin.OpenFirmware(); };
        Tray.QuitRequested += Quit;
        MainWin.Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
            Tray.CurrentIcon.Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());

        // the real-time path (MIDI -> engine -> DCS-BIOS) lives on its own thread; the UI timer below only refreshes the tray
        Ctl.StartCore();
        _ui = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _ui.Tick += (_, _) => UpdateTray();
        _ui.Start();

        if (bench)
        {
            VDev = loopback!.Device;
            Ctl.ScanPorts();
            for (int w = 0; w < 200 && !Ctl.Devices().Any(d => d.Uid == VirtualUid); w++) Thread.Sleep(10);   // core thread registers the device
            Ctl.Assign(VirtualUid, "encoder", 20, "AMPCD_BRT_CTL");
            DispatcherTimer? rt = null;
            rt = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            rt.Tick += (_, _) => { rt!.Stop(); Ctl.Run(); };
            rt.Start();
            OpenVirtualPanel();                                   // the UI is alive and animating while we measure
            int bi = Array.FindIndex(e.Args, a => a.Equals("--bench", StringComparison.OrdinalIgnoreCase));
            string outp = bi + 1 < e.Args.Length ? e.Args[bi + 1] : "bench.txt";
            int Arg(string name, int dflt) { int k = Array.FindIndex(e.Args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase)); return k >= 0 && k + 1 < e.Args.Length ? int.Parse(e.Args[k + 1]) : dflt; }
            Bench.Start(Ctl, loopback, benchListener!, benchExport, outp, Arg("--bench-load", 0), Arg("--bench-n", 400), () => Dispatcher.BeginInvoke(Quit));
        }
        else if (demo) SeedDemo();
        else Ctl.ScanPorts();
        bool toTray = e.Args.Contains("--tray", StringComparer.OrdinalIgnoreCase);
        if (demo && e.Args.Contains("--macro", StringComparer.OrdinalIgnoreCase))
        {
            Macros.Profile.Apps[0].Bindings.Add(new Core.Macros.MacroBinding { Input = "button:1", Label = "SAVE", Action = "ctrl+s" });
            Macros.SetMode(true);
        }
        int shot = Array.FindIndex(e.Args, a => a.Equals("--screenshot", StringComparison.OrdinalIgnoreCase));
        if (!toTray || shot >= 0) MainWin.Show();
        UpdateTray();
        if (shot >= 0 && shot + 1 < e.Args.Length) Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => SaveScreenshot(e.Args[shot + 1]));
        int fwShot = Array.FindIndex(e.Args, a => a.Equals("--firmware-shot", StringComparison.OrdinalIgnoreCase));
        if (fwShot >= 0 && fwShot + 1 < e.Args.Length)
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                var w = new FirmwareWindow(Ctl);
                w.Show();
                w.UpdateLayout();
                SavePng(w, (int)w.ActualWidth, (int)w.ActualHeight, e.Args[fwShot + 1]);
                Quit();
            });
        int shots = Array.FindIndex(e.Args, a => a.Equals("--demo-shots", StringComparison.OrdinalIgnoreCase));
        if (demo && shots >= 0 && shots + 1 < e.Args.Length) _ = DemoShots(e.Args[shots + 1]);
    }

    public VirtualFm1 AttachVirtual()
    {
        if (VDev is not null) return VDev;
        VirtualFm1 dev = null!;
        DeviceLink link = null!;
        link = Ctl.AddLink(b => dev.Feed(b));
        dev = new VirtualFm1(b => link.Feed(b), Convert.FromHexString(VirtualUid));
        VDev = dev;
        dev.Boot();
        return dev;
    }

    public void OpenVirtualPanel()
    {
        var dev = AttachVirtual();
        if (PanelWin is { IsLoaded: true }) { PanelWin.Show(); PanelWin.Activate(); return; }
        PanelWin = new VirtualPanelWindow(dev);
        PanelWin.Show();
    }

    /// <summary>Demo: a virtual FM-1 with the SELECT knob on the AMPCD brightness and button 1 on a real toggle switch.</summary>
    private void SeedDemo()
    {
        AttachVirtual();
        Ctl.Assign(VirtualUid, "encoder", 20, "AMPCD_BRT_CTL").Display.Label = "AMPCD BRT";
        var sw = Ctl.Catalog.Controls.FirstOrDefault(c => c.Outputs.Count > 0 && c.Outputs[0].Type == "integer" && c.Outputs[0].MaxValue == 1
                                                          && c.Inputs.Any(i => i.Interface == "action" && i.Argument == "TOGGLE"));
        if (sw is not null) Ctl.Assign(VirtualUid, "button", 1, sw.Identifier).Display.Label = sw.Identifier.Length > 16 ? sw.Identifier[..16] : sw.Identifier;
        DispatcherTimer? t = null;
        t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        t.Tick += (_, _) => { t!.Stop(); Ctl.Run(); UpdateTray(); };
        t.Start();
        OpenVirtualPanel();
    }

    private static void SavePng(System.Windows.Media.Visual v, int w, int h, string path)
    {
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bmp.Render(v);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var f = System.IO.File.Create(path);
        enc.Save(f);
    }

    /// <summary>Developer aid: drive the virtual FM-1 like a user (knob, toggle) and save the panel as PNGs.</summary>
    private async Task DemoShots(string dir)
    {
        System.IO.Directory.CreateDirectory(dir);
        await Task.Delay(1500);
        var dev = VDev!;
        var panel = PanelWin!.Panel;
        panel.UpdateLayout();
        void Shot(string name) => SavePng(panel, (int)panel.ActualWidth, (int)panel.ActualHeight, System.IO.Path.Combine(dir, name));
        Shot("cs_1_start.png");
        for (int i = 0; i < 3; i++) { dev.Turn(20, 1); await Task.Delay(120); }
        await Task.Delay(700);
        Shot("cs_2_knob.png");
        dev.Press(1); await Task.Delay(100); dev.Release(1); await Task.Delay(700);
        Shot("cs_3_toggle_on.png");
        dev.Press(1); await Task.Delay(100); dev.Release(1); await Task.Delay(700);
        Shot("cs_4_toggle_off.png");
        Ctl.Note($"fake DCS-BIOS last command: {_fakeBios?.Last}; commands sent: {Ctl.Runtime.Engine.Sent}");
        int online = Ctl.Devices().Count(d => d.State == "online");
        System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "cs_demo.txt"),
                                    string.Join(Environment.NewLine, $"last={_fakeBios?.Last}", $"sent={Ctl.Runtime.Engine.Sent}", $"online={online}"));
        Quit();
    }

    /// <summary>Developer aid: render the main window to a PNG and quit (no screen capture needed).</summary>
    private void SaveScreenshot(string path)
    {
        MainWin.UpdateLayout();
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)MainWin.ActualWidth, (int)MainWin.ActualHeight, 96, 96,
                                                                    System.Windows.Media.PixelFormats.Pbgra32);
        var back = new System.Windows.Media.DrawingVisual();          // the Fluent window backdrop is not part of the visual tree
        using (var dc = back.RenderOpen())
            dc.DrawRectangle(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2b, 0x2b, 0x2b)), null,
                             new Rect(0, 0, MainWin.ActualWidth, MainWin.ActualHeight));   // (the window brush is drawn by Render too)
        bmp.Render(back);
        bmp.Render(MainWin);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using (var f = System.IO.File.Create(path)) enc.Save(f);
        Quit();
    }

    public void ShowMain()
    {
        MainWin.Show();
        if (MainWin.WindowState == WindowState.Minimized) MainWin.WindowState = WindowState.Normal;
        MainWin.Activate();
    }

    private void UpdateTray()
    {
        string bios = Ctl.DcsBiosState();
        int online = Ctl.Devices().Count(d => d.State == "online");
        var state = bios == "error" ? TrayState.Problem : Ctl.Runtime.Engine.Running ? TrayState.Running : TrayState.Stopped;
        if (Macros.MacroMode)
        {
            Tray.SetState(TrayState.Running, $"DCS-FM1 매크로 동작 중 | FM-1 {online}");
            return;
        }
        Tray.SetState(state, $"DCS-FM1 {(state == TrayState.Running ? "RUNNING" : "stopped")} | FM-1 {online} | DCS-BIOS {bios}");
    }

    public void Quit()
    {
        Quitting = true;
        _ui?.Stop();
        _foreground?.Stop();
        MainWin.SaveMacros();
        Macros.Dispose();
        _biosTimer?.Stop();
        _fakeBios?.Dispose();
        Tray.Dispose();
        Ctl.Dispose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        timeEndPeriod(1);
        _single?.Dispose();
        base.OnExit(e);
    }
}
