using System.Windows;
using PcRemote.Services;

namespace PcRemote;

public partial class App : Application
{
    private Mutex? _singleInstance;

    public AppSettings Settings { get; private set; } = null!;
    public RemoteHost Host { get; private set; } = null!;
    public WebServer Web { get; private set; } = null!;
    public DiscoveryService Discovery { get; private set; } = null!;
    public BleServer Ble { get; private set; } = null!;

    public static new App Current => (App)Application.Current;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Hidden modes of the same exe: the unlock service (started by Windows as SYSTEM), its console test
        // mode, and the elevated install/remove steps of "Unlock with phone".
        if (e.Args.Length > 0)
        {
            switch (e.Args[0])
            {
                case "--unlock-service":
                    System.ServiceProcess.ServiceBase.Run(new Unlock.UnlockWindowsService());
                    Shutdown();
                    return;
                case "--lockscreen-input":
                    Unlock.LockScreenInput.RunHelper();
                    Shutdown();
                    return;
                case "--unlock-console":
                    Unlock.UnlockWindowsService.RunConsole(e.Args.Length > 1 ? e.Args[1] : Unlock.UnlockStore.DefaultPath);
                    Shutdown();
                    return;
                case "--admin-on":
                case "--admin-off":
                case "--admin-remove":
                    Shutdown(Installer.AdminMode.RunElevatedStep(e.Args[0]));
                    return;
                case "--setup-unlock":
                case "--remove-unlock":
                    int code = Unlock.UnlockSetup.RunElevatedStep(e.Args[0]);
                    Shutdown(code);
                    return;
                case "--video-test":
                    Services.Video.VideoSelfTest.Run(e.Args.Length > 1 ? e.Args[1] : null, e.Args.Length > 2 && int.TryParse(e.Args[2], out var mw) ? mw : 1920);
                    Shutdown();
                    return;
                case "--link-test":
                    // tests/pc/links.mjs: the invite address and how links are read, as JSON. Usage: --link-test <out.json>
                    System.IO.File.WriteAllText(e.Args.Length > 1 ? e.Args[1] : "link-test.json", System.Text.Json.JsonSerializer.Serialize(new
                    {
                        invite = Services.Remote.RemoteAccess.InviteTopicFor(Convert.FromBase64String("WlpaWlpaWlpaWlpaWlpaWlpaWlpaWlpaWlpaWlpaWlo="), "phone-1"),
                        plain = LinkHandler.Normalize("pcremote://join?n=A&id=1"),
                        other = LinkHandler.Normalize("https://example.com/#join?n=A"),
                        packed = LinkHandler.PackAddress("172.28.0.209"),
                        packedV6 = LinkHandler.PackAddress("fe80::1"),
                        message = LinkHandler.Normalize("Control A with PC Remote: copy this whole message, then in PC Remote on your PC open Control a PC and paste it.\n\npcremote://join?n=A&id=1"),
                    }));
                    Shutdown();
                    return;
                case "--code-join-test":
                    // tests/pc/code.mjs: the PC side of typing a code (Control a PC › Or a code), next to a running
                    // PC Remote that shows the code. Usage: --code-join-test <code> <out.txt>
                    string result;
                    try { result = await Services.Remote.ConnectCode.JoinAsync(e.Args[1], "code-join-test", CancellationToken.None); }
                    catch (Exception ex) { result = "error: " + ex.Message; }
                    System.IO.File.WriteAllText(e.Args.Length > 2 ? e.Args[2] : "code-join.txt", result);
                    Shutdown();
                    return;
                case "--ui-shot":
                    // Renders each page of the main window to PNG files (for checking the design) without starting
                    // any server, so it can run next to a real PC Remote. Usage: --ui-shot <folder>
                    Settings = AppSettings.Load();
                    Host = new RemoteHost(Settings);
                    Web = new WebServer(Host);
                    Discovery = new DiscoveryService(Host);
                    Ble = new BleServer(Host);
                    await UiShot.RunAsync(e.Args.Length > 1 ? e.Args[1] : ".");
                    Shutdown();
                    return;
                case "--viewer-test":
                    Settings = AppSettings.Load();
                    // Off the UI thread: the test waits on async work, which would deadlock here.
                    var vargs = e.Args;
                    Task.Run(() => Viewer.ViewerSelfTest.Run(vargs.Length > 1 ? vargs[1] : null, vargs.Length > 2 ? vargs[2] : "127.0.0.1",
                        vargs.Length > 3 && int.TryParse(vargs[3], out var vp) ? vp : AppSettings.DefaultPort)).Wait(TimeSpan.FromSeconds(60));
                    Shutdown();
                    return;
                case "--screens-test":
                    Settings = AppSettings.Load();
                    var sargs = e.Args;
                    Task.Run(() => Viewer.ScreensSelfTest.Run(sargs.Length > 1 ? sargs[1] : null)).Wait(TimeSpan.FromSeconds(120));
                    Shutdown();
                    return;
                case "--screens-ui-test":
                    Settings = AppSettings.Load();
                    ShutdownMode = ShutdownMode.OnExplicitShutdown;
                    await Viewer.ScreensUiTest.RunAsync(e.Args.Length > 1 ? e.Args[1] : ".");
                    Shutdown();
                    return;
                case "--update":
                    Shutdown(Services.UpdateCheck.RunUpdateStep(e.Args));
                    return;
                case "--update-test":
                    // Test copies only (PCREMOTE_TEST_DATA); otherwise it just exits.
                    if (!AppSettings.IsTestData) { Shutdown(2); return; }
                    Settings = AppSettings.Load();
                    var uargs = e.Args;
                    Task.Run(() => Services.UpdateCheck.SelfTest(uargs.Length > 1 ? uargs[1] : "update-test.txt")).Wait(TimeSpan.FromMinutes(5));
                    Shutdown();
                    return;
                case "--pointer-test":
                    Services.PointerTest.Run(e.Args.Length > 1 ? e.Args[1] : ".");
                    Shutdown();
                    return;
                case "--uninstall":
                    Installer.InstallerWindow.RunUninstall(quiet: e.Args.Contains("--quiet"));
                    Shutdown();
                    return;
            }
        }

        // Setup: run as PcRemote-Setup.exe (or with --install) to install for this Windows user.
        string exeName = System.IO.Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "");
        if (e.Args.Contains("--install") || exeName.Contains("setup", StringComparison.OrdinalIgnoreCase))
        {
            ShutdownMode = ShutdownMode.OnLastWindowClose;
            new Installer.InstallerWindow().Show();
            return;
        }

        // "Restart as administrator": wait for the old copy to exit before claiming the single-instance lock.
        int afterIdx = Array.IndexOf(e.Args, "--after");
        if (afterIdx >= 0 && afterIdx + 1 < e.Args.Length && int.TryParse(e.Args[afterIdx + 1], out int oldPid))
        {
            try { System.Diagnostics.Process.GetProcessById(oldPid).WaitForExit(15000); } catch { /* already gone */ }
        }

        // A clicked pcremote:// link (an invite): leave it for the running copy, or for this one once it's up.
        if (e.Args.FirstOrDefault(a => a.StartsWith("pcremote://", StringComparison.OrdinalIgnoreCase)) is { } link)
            LinkHandler.Leave(link);

        _singleInstance = new Mutex(true, "PcRemote.SingleInstance", out bool first);
        if (!first)
        {
            // Already running (maybe as administrator): ask it to show its window.
            try
            {
                using var showEvent = EventWaitHandle.OpenExisting(ShowEventName);
                showEvent.Set();
            }
            catch { MessageBox.Show("PC Remote is already running. Look for it in the system tray.", "PC Remote"); }
            Shutdown();
            return;
        }

        // "Always run as administrator": start the elevated copy through its task (no prompt) and step aside.
        if (!Installer.AdminMode.IsElevated && !e.Args.Contains("--no-admin") && !e.Args.Contains("--from-task") && Installer.AdminMode.Enabled)
        {
            bool wantWindow = !e.Args.Contains("--tray");
            _singleInstance.ReleaseMutex();
            _singleInstance.Dispose();
            _singleInstance = null;
            if (Installer.AdminMode.StartViaTask())
            {
                if (wantWindow) ShowAfterTaskStart();
                Shutdown();
                return;
            }
            _singleInstance = new Mutex(true, "PcRemote.SingleInstance", out _);
        }

        // A mistake in some window code (a status line, a list) is written to the log instead of closing PC Remote
        // and dropping every connected phone.
        DispatcherUnhandledException += (_, ex) =>
        {
            Log.Write($"Error in the window (PC Remote keeps running): {ex.Exception}");
            ex.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, ex) =>
        {
            Log.Write($"Background error (ignored): {ex.Exception.GetBaseException().Message}");
            ex.SetObserved();
        };

        Settings = AppSettings.Load();
        if (!AppSettings.IsTestData) LinkHandler.Register(); // a test copy doesn't take over clicked links
        _ = Task.Run(() => Unlock.UnlockSetup.IsInstalled); // warm the cache so the first phone isn't kept waiting
        Host = new RemoteHost(Settings);
        Web = new WebServer(Host);
        Discovery = new DiscoveryService(Host);
        Ble = new BleServer(Host);

        var window = new MainWindow();
        // --tray: started with Windows (stay in the tray); --show: from a shortcut (always open the window).
        bool show = e.Args.Contains("--show") || (!Settings.StartMinimized && !e.Args.Contains("--tray"));
        if (show) window.Show();

        // Another launch (shortcut, or a non-admin copy handing over) asks this one to show its window.
        var showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        new Thread(() =>
        {
            while (showRequest.WaitOne()) Dispatcher.BeginInvoke(window.ShowFromOtherLaunch);
        }) { IsBackground = true, Name = "show-request" }.Start();

        await Web.StartAsync();
        Discovery.Start();
        if (Settings.BluetoothEnabled) await Ble.StartAsync();
        Host.Remote.Start();
        window.RefreshStatus();
    }

    public async Task ExitAppAsync(bool startAdminTask = false)
    {
        Host.DisconnectAll();
        await Host.Extra.DisableAllAsync(); // phone screens go away; Windows moves their windows back
        Host.Extra.Dispose();
        Ble.Stop();
        Host.Remote.Stop(); // closes the router port
        Discovery.Stop();
        await Web.StopAsync();
        if (startAdminTask)
        {
            _singleInstance?.ReleaseMutex();
            _singleInstance?.Dispose();
            _singleInstance = null;
            if (Installer.AdminMode.StartViaTask()) ShowAfterTaskStart();
        }
        Shutdown();
    }

    private const string ShowEventName = "PcRemote.ShowWindow";

    /// <summary>The task-started (elevated) copy starts in the tray: once it's up, ask it to show its window.</summary>
    private static void ShowAfterTaskStart()
    {
        for (int i = 0; i < 40; i++)
        {
            Thread.Sleep(250);
            try
            {
                using var ev = EventWaitHandle.OpenExisting(ShowEventName);
                ev.Set();
                return;
            }
            catch { }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
