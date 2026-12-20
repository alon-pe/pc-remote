using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PcRemote.Services;
using PcRemote.Services.Video;

namespace PcRemote.Viewer;

/// <summary>What to share when starting "Be its screens": monitors (device names) and this PC's mouse and keyboard.</summary>
public sealed record ScreensChoice(IReadOnlySet<string> Monitors, bool UseInput, bool BeFriends = false);

/// <summary>
/// "Be its screens" (1.3.8, 1.4.0): this PC's monitors become extra screens for another PC. That PC adds one
/// virtual screen per chosen monitor here (the same driver as "phone as an extra screen") and streams each one.
/// One connection per monitor: the first is the signed-in one, the others join with its secret ("xsjoin") so they
/// aren't counted or asked about there. Each monitor can be given back and taken again (from here: the tab at the top
/// of each screen; from there: its bar's Screens menu), Pause gives back all of them, Stop ends it.
/// With "Use this PC's mouse and keyboard", they work the other PC (<see cref="InputForwarder"/>); Ctrl+Alt+Shift+M
/// hands them back to this PC and takes them again.
/// </summary>
public sealed class ScreensSession
{
    public static ScreensSession? Current { get; private set; }

    private sealed class Slot
    {
        public required MonitorInfo Mon;
        public required int N;
        public PcClient? Pc;
        public ScreenWindow? Win;
        public bool On, OnBeforePause;
    }

    private readonly PcClient _main;
    private readonly Func<int, string, Task<PcClient>> _openFurther;
    private readonly List<Slot> _slots;
    private readonly InputForwarder _input;
    private string? _secret;
    private PausedBar? _bar;
    private ScreensClipboard? _clip;
    private InputBanner? _banner;
    private bool _paused, _stopped, _useInput, _inputChosenHere, _handedBack;
    private readonly SemaphoreSlim _busy = new(1, 1);

    public string PcName => _main.PcName;
    public string PcId => _main.PcId;
    public bool Paused => _paused;
    public bool UseInput => _useInput;
    public bool InputActive => _input.Active;

    /// <summary>This PC's real monitors, left to right, numbered from 1 (the numbers the start panel shows).</summary>
    public static List<MonitorInfo> Monitors() =>
        Displays.GetMonitors().Where(m => !m.IsVirtual).OrderBy(m => m.X).ThenBy(m => m.Y).ToList();

    private ScreensSession(PcClient main, Func<int, string, Task<PcClient>> openFurther)
    {
        _main = main;
        _openFurther = openFurther;
        _slots = Monitors().Select((m, i) => new Slot { Mon = m, N = i + 1 }).ToList();
        _input = new InputForwarder(m => _main.SendAsync(m), ToggleInputByShortcut, OnEdgeHit);
    }

    /// <summary>Starts on [main] (signed in); [openFurther](screen number, secret) signs in one more connection.</summary>
    public static async Task StartAsync(PcClient main, Func<int, string, Task<PcClient>> openFurther, ScreensChoice choice)
    {
        Current?.Stop();
        var x = new ScreensSession(main, openFurther);
        Current = x;
        await x.RunAsync(choice);
    }

    private static readonly System.Windows.Threading.Dispatcher Ui = Application.Current.Dispatcher;

    private async Task RunAsync(ScreensChoice choice)
    {
        _main.Message += m => Ui.BeginInvoke(() => OnMainMessage(m));
        _main.Closed += reason => Ui.BeginInvoke(() =>
        {
            if (_stopped) return;
            Stop();
            MessageBox.Show(reason ?? $"{PcName} stopped using this PC's screens (or the connection was lost).", "PC Remote");
        });
        KeepAwake(true);
        SendEdge();
        SetClipboard(App.Current.Settings.ScreensClipboard);
        await ApplyAsync(choice);
        Log.Write($"Screens: showing {_slots.Count(s => s.On)} screen(s) of {PcName}{(_useInput ? ", with this PC's mouse and keyboard" : "")}");
    }

    /// <summary>Shows exactly the chosen monitors and sets mouse and keyboard (start, or "Choose screens…" later).</summary>
    public async Task ApplyAsync(ScreensChoice choice)
    {
        foreach (var slot in _slots)
        {
            bool want = choice.Monitors.Contains(slot.Mon.DeviceName); // none: mouse and keyboard only
            if (_paused) slot.OnBeforePause = want;
            else await SetScreenAsync(slot, want, report: false);
        }
        _useInput = choice.UseInput;
        if (choice.UseInput) _inputChosenHere = true;
        UpdateInput();
        ReportState();
    }

    /// <summary>The monitors showing now and the mouse/keyboard setting, for "Choose screens…".</summary>
    public ScreensChoice CurrentChoice() =>
        new(_slots.Where(s => _paused ? s.OnBeforePause : s.On).Select(s => s.Mon.DeviceName).ToHashSet(), _useInput);

    public Task SetScreenAsync(int n, bool on) => _slots.FirstOrDefault(s => s.N == n) is { } slot ? SetScreenAsync(slot, on, true) : Task.CompletedTask;

    private async Task SetScreenAsync(Slot slot, bool on, bool report)
    {
        if (_stopped || slot.On == on) return;
        await _busy.WaitAsync();
        try
        {
            if (on)
            {
                if (slot.Pc == null)
                {
                    if (!_slots.Any(s => s.Pc == _main)) slot.Pc = _main;
                    else
                    {
                        _secret ??= PcClient.Str(await Request(_main, new { t = "xsjoin" }, m => PcClient.Str(m, "t") == "xsjoin", TimeSpan.FromSeconds(10)), "ct");
                        var further = await _openFurther(slot.N, _secret);
                        slot.Pc = further;
                        further.Closed += _ => Ui.BeginInvoke(() => OnFurtherLost(slot, further));
                    }
                }
                slot.Win ??= new ScreenWindow(this, slot.Pc, slot.Mon, slot.N, ownsClient: slot.Pc != _main);
                slot.On = true;
                slot.Win.ShowAgain();
                slot.Win.HideCursor(_input.Active);
                await slot.Win.StartAsync();
            }
            else
            {
                slot.On = false;
                if (slot.Win != null) await slot.Win.PauseAsync();
            }
        }
        catch (Exception ex)
        {
            Log.Write($"Screens: monitor {slot.N}: {ex.Message}");
            slot.On = false;
        }
        finally { _busy.Release(); }
        UpdateInput();
        if (report) ReportState();
    }

    /// <summary>
    /// 1.5.1: a further screen's own connection dropped (a Wi-Fi blip): its window used to stay frozen on the last
    /// picture. It closes and the screen is taken again (twice at most); if that fails it's given back.
    /// </summary>
    private async void OnFurtherLost(Slot slot, PcClient lost)
    {
        if (_stopped || slot.Pc != lost) return;
        bool wanted = _paused ? slot.OnBeforePause : slot.On;
        slot.Win?.Close();
        slot.Win = null;
        slot.Pc = null;
        slot.On = false;
        Log.Write($"Screens: monitor {slot.N}: its connection dropped{(wanted && !_paused ? ", taking it again" : "")}");
        if (!wanted || _paused) { ReportState(); return; }
        for (int i = 0; i < 2 && !_stopped && !_paused && !slot.On; i++)
        {
            await Task.Delay(1500 * (i + 1));
            if (_stopped || _paused || slot.Pc != null) return;
            _secret = null; // a fresh one: the old may have ended with it
            await SetScreenAsync(slot, true, report: true);
        }
        if (!slot.On && !_stopped) { ReportState(); UpdateInput(); }
    }

    /// <summary>1.5.1: shared clipboard on or off (Settings).</summary>
    public void SetClipboard(bool on)
    {
        if (on == (_clip != null) || _stopped) return;
        if (on) _clip = new ScreensClipboard(_main, Note);
        else { _clip!.Dispose(); _clip = null; }
    }

    /// <summary>A note at the bottom of a screen showing (or the log, with none showing).</summary>
    private void Note(string text)
    {
        if (_slots.FirstOrDefault(s => s.On && s.Win != null)?.Win is { } w) w.Flash(text);
        else Log.Write($"Screens: {text}");
    }

    /// <summary>1.5.1: Performance / Balanced / Quality for the screens (Settings, or the tab at the top).</summary>
    public async void SetPicture(string mode)
    {
        mode = mode is "performance" or "quality" ? mode : "balanced";
        lock (App.Current.Settings) { App.Current.Settings.ScreensPicture = mode; App.Current.Settings.Save(); }
        foreach (var s in _slots.Where(s => s.On && s.Win != null)) await s.Win!.RestartPictureAsync();
    }

    // ---------------------------------------------------------------- mouse across the edge (1.5.1)

    /// <summary>Where the other PC is from this one: "", "left" or "right" (Settings, the tab here, its bar there).</summary>
    public static string Edge => App.Current.Settings.ScreensEdge;

    /// <summary>Tells the other PC which of its sides faces this one (its pointer comes back here past that side).</summary>
    private void SendEdge() =>
        _ = _main.SendAsync(new { t = "xsedgeset", side = Edge switch { "left" => "right", "right" => "left", _ => "" } });

    public void SetEdge(string side)
    {
        side = side is "left" or "right" ? side : "";
        lock (App.Current.Settings) { App.Current.Settings.ScreensEdge = side; App.Current.Settings.Save(); }
        SendEdge();
        if (side.Length == 0 && _handedBack) _handedBack = false; // no edge to come back by: the shortcut again
        UpdateInput();
        ReportState();
    }

    /// <summary>The other PC's pointer went past its side facing this PC: mouse and keyboard back here, the pointer
    /// at this PC's edge (same height).</summary>
    private void OnPointerCameBack(double fy)
    {
        if (!_input.Active || Edge.Length == 0) return;
        _handedBack = true;
        UpdateInput();
        var (x, y) = EdgePoint(Edge, fy, inset: 3);
        SetCursorPos(x, y);
    }

    /// <summary>This PC's pointer reached the edge toward the other PC: mouse and keyboard go there, its pointer
    /// appears at its side facing this PC.</summary>
    private void OnEdgeHit(double fy)
    {
        if (!_handedBack || _stopped || _paused || !_useInput) return;
        _handedBack = false;
        _ = _main.SendAsync(new { t = "xsenter", y = fy });
        UpdateInput();
    }

    /// <summary>A point at the [side] edge of this PC's screens, [fy] of the way down (on a monitor there).</summary>
    internal static (int X, int Y) EdgePoint(string side, double fy, int inset)
    {
        var mons = Displays.GetMonitors();
        int top = mons.Min(m => m.Y), bottom = mons.Max(m => m.Y + m.Height);
        int y = top + (int)Math.Round(Math.Clamp(fy, 0, 1) * (bottom - top - 1));
        var edge = side == "left"
            ? mons.OrderBy(m => m.X).ThenBy(m => Math.Abs(m.Y + m.Height / 2 - y)).First()
            : mons.OrderByDescending(m => m.X + m.Width).ThenBy(m => Math.Abs(m.Y + m.Height / 2 - y)).First();
        var on = mons.Where(m => y >= m.Y && y < m.Y + m.Height).OrderBy(m => side == "left" ? m.X : -(m.X + m.Width)).FirstOrDefault() ?? edge;
        y = Math.Clamp(y, on.Y, on.Y + on.Height - 1);
        return (side == "left" ? on.X + inset : on.X + on.Width - 1 - inset, y);
    }

    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);

    private void ReportState() => _ = _main.SendAsync(new
    {
        t = "xsstate", on = !_stopped, paused = _paused, input = _useInput, edge = Edge,
        screens = _slots.Select(s => new { n = s.N, on = _paused ? s.OnBeforePause : s.On }).ToArray(),
    });

    private async void OnMainMessage(JsonElement m)
    {
        _clip?.OnMessage(m);
        if (PcClient.Str(m, "t") == "xsedge") { OnPointerCameBack(m.TryGetProperty("y", out var ey) && ey.TryGetDouble(out var fy) ? fy : 0.5); return; }
        if (PcClient.Str(m, "t") != "xsctl") return;
        bool Flag(string k) => m.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
        if (m.TryGetProperty("pause", out _)) { if (Flag("pause")) Pause(); else Resume(); }
        else if (m.TryGetProperty("edge", out var edge)) SetEdge(edge.GetString() ?? "");
        else if (m.TryGetProperty("screen", out var n) && n.TryGetInt32(out int nv)) await SetScreenAsync(nv, Flag("on"));
        else if (m.TryGetProperty("input", out _))
        {
            // 1.5.0: the other PC can hand this PC's mouse and keyboard back, and take them again only if someone
            // here chose to use them (never switched on from there alone).
            if (!Flag("input") || _inputChosenHere) SetUseInput(Flag("input"), fromHere: false);
            else ReportState();
        }
    }

    // ---------------------------------------------------------------- mouse and keyboard

    public void SetUseInput(bool on, bool fromHere = true)
    {
        _useInput = on;
        if (on && fromHere) _inputChosenHere = true;
        // Only a choice made here is kept for next time.
        if (fromHere) lock (App.Current.Settings) { App.Current.Settings.ScreensUseInput = on; App.Current.Settings.Save(); }
        UpdateInput();
        ReportState();
    }

    /// <summary>Ctrl+Alt+Shift+M: mouse and keyboard back to this PC, or to the other one again.</summary>
    private void ToggleInputByShortcut()
    {
        if (_stopped) return;
        // With the edge on, the shortcut hands them back (and takes them again) like the edge does.
        if (_useInput && Edge.Length > 0 && !_paused) { _handedBack = !_handedBack; UpdateInput(); return; }
        SetUseInput(!_input.Active);
    }

    /// <summary>Sends this PC's mouse and keyboard while that's wanted and not paused. The pointer is parked where it's
    /// hidden: in the middle of a screen window, or with no monitor showing (1.4.3), on a banner at the top.</summary>
    private void UpdateInput()
    {
        var park = _slots.FirstOrDefault(s => s.On && s.Win != null);
        bool want = _useInput && !_paused && !_stopped && !_handedBack;
        _input.WatchEdge(_useInput && !_paused && !_stopped && _handedBack ? Edge : "");
        bool was = _input.Active;
        if (want)
        {
            Point at;
            if (park != null)
            {
                _banner?.Close();
                _banner = null;
                at = new Point(park.Mon.X + park.Mon.Width / 2, park.Mon.Y + park.Mon.Height / 2);
            }
            else
            {
                if (_banner == null) { _banner = new InputBanner(PcName, Edge); _banner.Show(); }
                at = _banner.Centre();
            }
            _input.Start(at);
            if (!was) park?.Win?.Flash($"This PC's mouse and keyboard now work {PcName}. Ctrl+Alt+Shift+M gives them back to this PC.");
        }
        else
        {
            if (was) _input.Stop();
            _banner?.Close();
            _banner = null;
        }
        foreach (var s in _slots) s.Win?.HideCursor(_input.Active);
    }

    // ---------------------------------------------------------------- pause / stop

    public async void Pause()
    {
        if (_paused || _stopped) return;
        foreach (var s in _slots) s.OnBeforePause = s.On;
        _paused = true;
        UpdateInput();
        ReportState();
        foreach (var s in _slots.Where(s => s.On))
        {
            s.On = false;
            if (s.Win != null) await s.Win.PauseAsync();
        }
        // 1.5.1: stopped (from here or there) while the screens were being given back: no paused bar left behind.
        if (_stopped || !_paused) return;
        KeepAwake(false);
        _bar?.Close();
        _bar = new PausedBar(this);
        _bar.Show();
    }

    public async void Resume()
    {
        if (!_paused || _stopped) return;
        _paused = false;
        _bar?.Close();
        _bar = null;
        KeepAwake(true);
        foreach (var s in _slots.Where(s => s.OnBeforePause)) await SetScreenAsync(s, true, report: false);
        UpdateInput();
        ReportState();
    }

    public async void Stop()
    {
        if (_stopped) return;
        _stopped = true;
        if (Current == this) Current = null;
        _input.Dispose();
        _clip?.Dispose();
        _clip = null;
        _bar?.Close();
        _bar = null;
        _banner?.Close();
        _banner = null;
        KeepAwake(false);
        try { await _main.SendAsync(new { t = "xsstate", on = false }); } catch { }
        foreach (var s in _slots.Where(s => s.Win != null)) await s.Win!.StopAsync();
        foreach (var s in _slots.Where(s => s.Win == null && s.Pc != null && s.Pc != _main)) await s.Pc!.DisposeAsync();
        await _main.DisposeAsync();
        Log.Write($"Screens: stopped showing {PcName}'s screens");
    }

    /// <summary>"Choose screens…": the start panel again; applies what's picked.</summary>
    public async void Choose()
    {
        var picked = ScreensStartWindow.Ask(PcName, null, CurrentChoice());
        if (picked == null || _stopped) return;
        Remember(picked);
        await ApplyAsync(picked);
    }

    /// <summary>Keeps the choice for next time.</summary>
    public static void Remember(ScreensChoice c)
    {
        var s = App.Current.Settings;
        lock (s)
        {
            // [] = all of them; "none" = mouse and keyboard only (nothing ticked).
            s.ScreensMonitors = c.Monitors.Count == 0 ? ["none"] : Monitors().All(m => c.Monitors.Contains(m.DeviceName)) ? [] : [.. c.Monitors];
            s.ScreensUseInput = c.UseInput;
            s.Save();
        }
    }

    /// <summary>Sends [message] and waits for the first message that [match]es.</summary>
    internal static async Task<JsonElement> Request(PcClient pc, object message, Func<JsonElement, bool> match, TimeSpan timeout)
    {
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        void On(JsonElement m) { if (match(m)) reply.TrySetResult(m); }
        pc.Message += On;
        try
        {
            await pc.SendAsync(message);
            return await reply.Task.WaitAsync(timeout);
        }
        finally { pc.Message -= On; }
    }

    // While showing the screens nobody touches this PC: keep its monitors from turning off and it from sleeping.
    private static void KeepAwake(bool on) =>
        SetThreadExecutionState(on ? ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED : ES_CONTINUOUS);

    private const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 0x1, ES_DISPLAY_REQUIRED = 0x2;
    [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint flags);
}

/// <summary>One of the other PC's (virtual) screens, full screen on one monitor here.</summary>
internal sealed class ScreenWindow : Window
{
    private readonly ScreensSession _owner;
    private readonly PcClient _pc;
    private readonly MonitorInfo _mon;
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _wait = new() { Foreground = Brushes.White, Opacity = 0.8, FontSize = 18, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 700 };
    private readonly Border _note;
    private readonly TextBlock _noteText = new() { Foreground = Brushes.White, FontSize = 15, TextWrapping = TextWrapping.Wrap, MaxWidth = 640 };
    private readonly Border _menu;
    private readonly Button _inputButton;
    private readonly Button _edgeButton;
    private readonly Button _pictureButton;
    private WriteableBitmap? _bitmap;
    private readonly H264Decoder _decoder = new();
    private readonly Queue<byte[]> _packets = new();
    private readonly AutoResetEvent _packetReady = new(false);
    private volatile bool _closing, _showing;
    private readonly bool _ownsClient;
    private System.Windows.Threading.DispatcherTimer? _noteTimer;

    public ScreenWindow(ScreensSession owner, PcClient pc, MonitorInfo mon, int number, bool ownsClient)
    {
        _owner = owner;
        _pc = pc;
        _mon = mon;
        _ownsClient = ownsClient;
        Title = $"{owner.PcName} · screen {number} — PC Remote";
        Icon = Application.Current.MainWindow?.Icon;
        Background = Brushes.Black;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowActivated = false;
        _wait.Text = $"Adding a screen on {owner.PcName}…";

        // The tab at the top: this monitor back, mouse and keyboard, choose screens, pause, stop.
        _inputButton = Btn("", (_, _) => _owner.SetUseInput(!_owner.UseInput));
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(new TextBlock { Text = $"Monitor {number} · {owner.PcName}", Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
        panel.Children.Add(Btn("Give this monitor back", async (_, _) => { CloseMenu(); await _owner.SetScreenAsync(number, false); }));
        panel.Children.Add(_inputButton);
        _edgeButton = Btn("", (_, _) => _owner.SetEdge(ScreensSession.Edge switch { "" => "right", "right" => "left", _ => "" }));
        panel.Children.Add(_edgeButton);
        _pictureButton = Btn("", (_, _) => _owner.SetPicture(App.Current.Settings.ScreensPicture switch { "balanced" => "performance", "performance" => "quality", _ => "balanced" }));
        panel.Children.Add(_pictureButton);
        panel.Children.Add(Btn("Choose screens…", (_, _) => { CloseMenu(); _owner.Choose(); }));
        panel.Children.Add(Btn("Pause", (_, _) => { CloseMenu(); _owner.Pause(); }));
        panel.Children.Add(Btn("Stop", (_, _) => _owner.Stop()));
        _menu = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x15, 0x17, 0x1C)),
            CornerRadius = new CornerRadius(0, 0, 10, 10),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Padding = new Thickness(14, 6, 8, 6),
            Child = panel,
            Visibility = Visibility.Collapsed,
        };
        var tab = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x90, 0x15, 0x17, 0x1C)),
            CornerRadius = new CornerRadius(0, 0, 8, 8),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Padding = new Thickness(14, 1, 14, 3),
            Child = new TextBlock { Text = "▾", Foreground = Brushes.White, FontSize = 11 },
            ToolTip = "PC Remote: this monitor, mouse and keyboard, pause or stop (while this PC's mouse works the other PC, Ctrl+Alt+Shift+M first)",
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        tab.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            _inputButton.Content = _owner.UseInput ? "Mouse and keyboard: this PC's" : "Mouse and keyboard: its own only";
            _inputButton.ToolTip = _owner.UseInput ? $"Now this PC's mouse and keyboard work {_owner.PcName} too. Click to stop that."
                : $"Click to use this PC's mouse and keyboard on {_owner.PcName} (Ctrl+Alt+Shift+M switches back and forth).";
            _edgeButton.Content = ScreensSession.Edge switch
            {
                "left" => $"Mouse across the edge: {_owner.PcName} on the left",
                "right" => $"Mouse across the edge: {_owner.PcName} on the right",
                _ => "Mouse across the edge: off",
            };
            _edgeButton.ToolTip = "With this PC's mouse and keyboard on: move the mouse off that edge of this PC's screens to work " +
                                  $"{_owner.PcName}, and off its far edge to come back. Click to change: off, right, left.";
            _pictureButton.Content = App.Current.Settings.ScreensPicture switch
            {
                "performance" => "Picture: performance", "quality" => "Picture: quality", _ => "Picture: balanced",
            };
            _pictureButton.ToolTip = "Performance: smoothest (60 pictures a second, a bit softer). Quality: sharpest text (30 a second). " +
                                     "Balanced: in between. Click to change.";
            _menu.Visibility = Visibility.Visible;
        };
        _menu.MouseLeave += (_, _) => CloseMenu();
        _note = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x15, 0x17, 0x1C)),
            CornerRadius = new CornerRadius(10),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 40),
            Padding = new Thickness(18, 12, 18, 12),
            Child = _noteText,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };

        var root = new Grid();
        root.Children.Add(_wait);
        root.Children.Add(_image);
        root.Children.Add(tab);
        root.Children.Add(_menu);
        root.Children.Add(_note);
        Content = root;

        SourceInitialized += (_, _) =>
        {
            // Onto its monitor (physical pixels), then full screen there.
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowPos(hwnd, IntPtr.Zero, mon.X + 20, mon.Y + 20, Math.Max(200, mon.Width - 40), Math.Max(200, mon.Height - 40), 0x0014);
            Dispatcher.BeginInvoke(() => WindowState = WindowState.Maximized);
        };
        _pc.Frame += OnFrame;
        _pc.Message += m => Dispatcher.BeginInvoke(() => OnMessage(m));
        new Thread(DecodeLoop) { IsBackground = true, Name = "screens-decode" }.Start();
        Closed += (_, _) => { _closing = true; _packetReady.Set(); };
    }

    private void CloseMenu() => _menu.Visibility = Visibility.Collapsed;

    /// <summary>Shows it (again after a hide): WPF won't show a maximized window without activating it, so it's shown
    /// restored on its monitor, then maximized there.</summary>
    public void ShowAgain()
    {
        if (IsVisible) return;
        bool max = WindowState == WindowState.Maximized;
        if (max) WindowState = WindowState.Normal;
        Show();
        if (max) WindowState = WindowState.Maximized;
    }

    private static Button Btn(string text, RoutedEventHandler click)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 6, 0), Padding = new Thickness(12, 3, 12, 3) };
        b.Click += click;
        return b;
    }

    /// <summary>While this PC's mouse works the other PC its pointer is parked here: hidden.</summary>
    public void HideCursor(bool hide) => Cursor = hide ? System.Windows.Input.Cursors.None : null;

    /// <summary>A message at the bottom for a few seconds.</summary>
    public void Flash(string text)
    {
        _noteText.Text = text;
        _note.Visibility = Visibility.Visible;
        _noteTimer?.Stop();
        _noteTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _noteTimer.Tick += (_, _) => { _note.Visibility = Visibility.Collapsed; _noteTimer?.Stop(); };
        _noteTimer.Start();
    }

    /// <summary>Asks for the virtual screen there (sized like this monitor), then for its picture.</summary>
    public async Task StartAsync()
    {
        _wait.Text = $"Adding a screen on {_owner.PcName}…";
        _wait.Visibility = Visibility.Visible;
        try
        {
            var r = await ScreensSession.Request(_pc, new { t = "xs", on = true, w = _mon.Width, h = _mon.Height },
                m => PcClient.Str(m, "t") == "xs" && m.TryGetProperty("on", out _), TimeSpan.FromMinutes(3));
            if (!r.TryGetProperty("on", out var on) || on.ValueKind != JsonValueKind.True)
            {
                _wait.Text = $"{_owner.PcName} couldn't add a screen: {PcClient.Str(r, "error")}";
                return;
            }
            _showing = true;
            await SendPictureRequestAsync();
        }
        catch (Exception ex) { _wait.Text = $"{_owner.PcName} didn't add a screen ({ex.Message})."; }
    }

    /// <summary>
    /// The picture as chosen (1.5.1): Performance = smooth (60 fps, lighter, at most 1920 wide), Balanced, Quality =
    /// sharp text (more detail, 30 fps). All ask for the low-delay mode (fewer pictures waiting on the way).
    /// </summary>
    private Task SendPictureRequestAsync()
    {
        var (q, vfps, maxW) = App.Current.Settings.ScreensPicture switch
        {
            "performance" => (45, 60, 1920),
            "quality" => (90, 30, 3840),
            _ => (70, 60, 3840),
        };
        return _pc.SendAsync(new { t = "scr", on = true, xs = true, w = Math.Min(_mon.Width, maxW), q, fps = 30, vc = new[] { "h264" }, vfps, ptr = true, lowlat = true });
    }

    /// <summary>The picture setting changed: ask again (the stream restarts with it).</summary>
    public Task RestartPictureAsync() => _showing ? SendPictureRequestAsync() : Task.CompletedTask;

    /// <summary>This monitor back: the screen there goes away (its windows move to the others), this window hides.</summary>
    public async Task PauseAsync()
    {
        _showing = false;
        try
        {
            await _pc.SendAsync(new { t = "scr", on = false });
            await _pc.SendAsync(new { t = "xs", on = false });
        }
        catch { }
        _image.Source = null;
        _bitmap = null;
        Hide();
    }

    public async Task StopAsync()
    {
        await PauseAsync();
        Close();
        if (_ownsClient) _ = Task.Delay(500).ContinueWith(_ => _pc.DisposeAsync().AsTask()); // the main one is the session's
    }

    private void OnMessage(JsonElement m)
    {
        if (PcClient.Str(m, "t") == "scr" && m.TryGetProperty("on", out var on) && on.ValueKind == JsonValueKind.False && _showing)
        {
            _wait.Text = PcClient.Str(m, "reason");
            _wait.Visibility = Visibility.Visible;
        }
    }

    private void OnFrame(byte[] data)
    {
        if (data.Length < 2 || data[0] == (byte)'A' || !_showing) return; // no sound here
        lock (_packets) _packets.Enqueue(data);
        _packetReady.Set();
    }

    private void DecodeLoop()
    {
        while (!_closing)
        {
            _packetReady.WaitOne(500);
            while (true)
            {
                byte[]? p;
                bool last;
                lock (_packets) { p = _packets.Count > 0 ? _packets.Dequeue() : null; last = _packets.Count == 0; }
                if (p == null || _closing) break;
                // 1.5.1: behind? Every picture is decoded (each builds on the one before) but only the newest drawn.
                try { DecodeOne(p, draw: last); } catch (Exception ex) { Log.Write($"Screens: decode failed: {ex.Message}"); }
                _ = _pc.SendAsync(new { t = "ack" });
            }
        }
        _decoder.Dispose();
    }

    private void DecodeOne(byte[] p, bool draw)
    {
        if (p.Length > 6 && p[0] == (byte)'V')
        {
            int w = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(2)), h = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(4));
            var pic = _decoder.Decode(p, 6, p.Length - 6);
            if (pic == null || !draw) return;
            Dispatcher.Invoke(() =>
            {
                if (_bitmap == null || _bitmap.PixelWidth != w || _bitmap.PixelHeight != h)
                {
                    _bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
                    _image.Source = _bitmap;
                }
                _bitmap.Lock();
                H264Decoder.ToBgra(pic, w, h, _bitmap.BackBuffer, _bitmap.BackBufferStride);
                _bitmap.AddDirtyRect(new Int32Rect(0, 0, w, h));
                _bitmap.Unlock();
                _wait.Visibility = Visibility.Collapsed;
            });
        }
        else if (p.Length > 2 && p[0] == 0xFF && p[1] == 0xD8)
        {
            Dispatcher.Invoke(() =>
            {
                using var ms = new System.IO.MemoryStream(p);
                _image.Source = BitmapFrame.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                _bitmap = null;
                _wait.Visibility = Visibility.Collapsed;
            });
        }
    }

    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}

/// <summary>While paused: a small bar at the top of this PC's main screen with Resume and Stop.</summary>
/// <summary>
/// Mouse and keyboard only (1.4.3, no monitor showing): a banner at the top of the main screen saying so. This PC's
/// pointer is parked on it, hidden there.
/// </summary>
internal sealed class InputBanner : Window
{
    public InputBanner(string pcName, string edge = "")
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Cursor = System.Windows.Input.Cursors.None;
        Width = 620;
        Height = 58;
        var area = SystemParameters.WorkArea;
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Top;
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var line = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        line.Children.Add(new TextBlock { Text = "●  ", Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x5A, 0x5A)) });
        line.Children.Add(new TextBlock { Text = $"This PC's mouse and keyboard are working {pcName}", Foreground = Brushes.White, FontWeight = FontWeights.SemiBold });
        text.Children.Add(line);
        text.Children.Add(new TextBlock { Text = edge.Length > 0
                ? $"Move the mouse off {pcName}'s {(edge == "left" ? "right" : "left")} edge, or Ctrl+Alt+Shift+M, to come back here"
                : "Ctrl+Alt+Shift+M gives them back to this PC (and again to " + pcName + ")", Foreground = Brushes.White, Opacity = 0.7, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center });
        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x15, 0x17, 0x1C)),
            CornerRadius = new CornerRadius(0, 0, 10, 10),
            Child = text,
        };
    }

    /// <summary>Its middle in physical pixels (after Show), where the pointer is parked.</summary>
    public Point Centre()
    {
        GetWindowRect(new WindowInteropHelper(this).Handle, out var r);
        return new Point((r.L + r.R) / 2, (r.T + r.B) / 2);
    }

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
}

internal sealed class PausedBar : Window
{
    public PausedBar(ScreensSession owner)
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock { Text = $"{owner.PcName}'s screens are paused", Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
        var resume = new Button { Content = "Resume", Padding = new Thickness(12, 2, 12, 2), Margin = new Thickness(0, 0, 6, 0) };
        resume.Click += (_, _) => owner.Resume();
        var stop = new Button { Content = "Stop", Padding = new Thickness(12, 2, 12, 2) };
        stop.Click += (_, _) => owner.Stop();
        row.Children.Add(resume);
        row.Children.Add(stop);
        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x15, 0x17, 0x1C)),
            CornerRadius = new CornerRadius(0, 0, 10, 10),
            Padding = new Thickness(14, 6, 8, 6),
            Child = row,
        };
        SizeChanged += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Left = area.Left + (area.Width - ActualWidth) / 2;
            Top = area.Top;
        };
    }
}
