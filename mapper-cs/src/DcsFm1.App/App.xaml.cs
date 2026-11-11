using System.Windows;
using System.Windows.Threading;
using DcsFm1.Core;

namespace DcsFm1.App;

public partial class App : Application
{
    private Mutex? _single;
    private EventWaitHandle? _showEvent;
    private DispatcherTimer? _pump, _tick, _slow;

    public AppController Ctl { get; private set; } = null!;
    public TrayHost Tray { get; private set; } = null!;
    public MainWindow MainWin { get; private set; } = null!;
    public bool Quitting { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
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

        Ctl = new AppController(midi: new NAudioBackend());
        Ctl.StartDcsBios();
        Tray = new TrayHost();
        MainWin = new MainWindow(Ctl);
        Tray.OpenRequested += ShowMain;
        Tray.RunRequested += () => { Ctl.Run(); UpdateTray(); };
        Tray.StopRequested += () => { Ctl.Stop(); UpdateTray(); };
        Tray.FirmwareRequested += () => { ShowMain(); MainWin.OpenFirmware(); };
        Tray.QuitRequested += Quit;
        MainWin.Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
            Tray.CurrentIcon.Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());

        _pump = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromMilliseconds(5) };
        _pump.Tick += (_, _) => Ctl.Pump();                       // MIDI bytes -> links, on the UI thread
        _tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _tick.Tick += (_, _) => Ctl.Runtime.Tick();
        _slow = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _slow.Tick += (_, _) => { foreach (var c in Ctl.Runtime.CheckConnections()) Ctl.Note(c); UpdateTray(); };
        _pump.Start(); _tick.Start(); _slow.Start();

        Ctl.ScanPorts();
        bool toTray = e.Args.Contains("--tray", StringComparer.OrdinalIgnoreCase);
        int shot = Array.FindIndex(e.Args, a => a.Equals("--screenshot", StringComparison.OrdinalIgnoreCase));
        if (!toTray || shot >= 0) MainWin.Show();
        UpdateTray();
        if (shot >= 0 && shot + 1 < e.Args.Length) Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => SaveScreenshot(e.Args[shot + 1]));
    }

    /// <summary>Developer aid: render the main window to a PNG and quit (no screen capture needed).</summary>
    private void SaveScreenshot(string path)
    {
        MainWin.UpdateLayout();
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)MainWin.ActualWidth, (int)MainWin.ActualHeight, 96, 96,
                                                                    System.Windows.Media.PixelFormats.Pbgra32);
        var back = new System.Windows.Media.DrawingVisual();          // the Fluent window backdrop is not part of the visual tree
        using (var dc = back.RenderOpen())
            dc.DrawRectangle(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x20, 0x20, 0x20)), null,
                             new Rect(0, 0, MainWin.ActualWidth, MainWin.ActualHeight));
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
        Tray.SetState(state, $"DCS-FM1 {(state == TrayState.Running ? "RUNNING" : "stopped")} | FM-1 {online} | DCS-BIOS {bios}");
    }

    public void Quit()
    {
        Quitting = true;
        _pump?.Stop(); _tick?.Stop(); _slow?.Stop();
        Tray.Dispose();
        Ctl.Dispose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _single?.Dispose();
        base.OnExit(e);
    }
}
