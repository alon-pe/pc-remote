using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PcRemote.Services.Video;

namespace PcRemote.Viewer;

/// <summary>
/// Shows another PC's screen and sends this PC's mouse and keyboard to it (Parsec-style).
///   - While "in control", every key goes to the other PC, Win, Alt+Tab and Ctrl+Esc included (a keyboard hook).
///   - Ctrl+Alt+Shift+M, or the tab at the top, opens the overlay: pause control (just watch), screens, quality,
///     full screen, Ctrl+Alt+Del options, disconnect.
/// </summary>
public sealed class ViewerWindow : Window
{
    private readonly PcClient _pc;
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private WriteableBitmap? _bitmap;
    private readonly Border _overlay;
    private readonly Border _tab;
    private readonly TextBlock _status = new() { Foreground = Brushes.White, Opacity = 0.75, FontSize = 12, Margin = new Thickness(0, 6, 0, 0) };
    private readonly StackPanel _screens = new() { Orientation = Orientation.Horizontal };
    private readonly Button _pauseButton;
    private bool _paused;
    private bool _overlayOpen;
    private int _quality = 1; // 0 data saver, 1 balanced, 2 sharp
    private int _monitor = -1;
    private int _videoW, _videoH;

    // decoding happens on its own thread; the newest packet wins
    private readonly H264Decoder _decoder = new();
    private readonly object _decodeGate = new();
    private readonly Queue<byte[]> _packets = new();
    private readonly AutoResetEvent _packetReady = new(false);
    private volatile bool _closing;
    private int _frames, _bytes;
    private DateTime _lastPicture = DateTime.UtcNow;
    private DateTime _lastKfAsk = DateTime.MinValue;

    public ViewerWindow(PcClient pc)
    {
        _pc = pc;
        Title = $"{pc.PcName} — PC Remote";
        Background = Brushes.Black;
        Width = 1280; Height = 760;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Icon = Application.Current.MainWindow?.Icon;

        // ---- overlay panel
        _pauseButton = OverlayButton("Pause control", (_, _) => SetPaused(!_paused));
        var qualityRow = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (label, q) in new[] { ("Data saver", 0), ("Balanced", 1), ("Sharp", 2) })
            qualityRow.Children.Add(OverlayButton(label, (_, _) => { _quality = q; StartScreen(); }));
        var keysRow = new StackPanel { Orientation = Orientation.Horizontal };
        // Windows never takes Ctrl+Alt+Del from software: these are what that screen offers.
        keysRow.Children.Add(OverlayButton("Task Manager", (_, _) => _ = _pc.SendAsync(new { t = "power", @do = "taskmgr" })));
        keysRow.Children.Add(OverlayButton("Lock", (_, _) => _ = _pc.SendAsync(new { t = "power", @do = "lock" })));
        keysRow.Children.Add(OverlayButton("Sign out…", (_, _) =>
        {
            if (MessageBox.Show(this, $"Sign out of {_pc.PcName}? Unsaved work there may be lost.", "PC Remote",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                _ = _pc.SendAsync(new { t = "power", @do = "signout" });
        }));
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock { Text = pc.PcName, Foreground = Brushes.White, FontSize = 16, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(_status);
        panel.Children.Add(Section("Control"));
        var controlRow = new StackPanel { Orientation = Orientation.Horizontal };
        controlRow.Children.Add(_pauseButton);
        controlRow.Children.Add(OverlayButton("Full screen", (_, _) => ToggleFullScreen()));
        controlRow.Children.Add(OverlayButton("Disconnect", (_, _) => Close()));
        panel.Children.Add(controlRow);
        panel.Children.Add(Section("Screen"));
        panel.Children.Add(_screens);
        panel.Children.Add(Section("Quality"));
        panel.Children.Add(qualityRow);
        _clipButton = OverlayButton("Share clipboard: on", (_, _) => SetClipboardSharing(!_shareClipboard));
        var filesRow = new StackPanel { Orientation = Orientation.Horizontal };
        filesRow.Children.Add(OverlayButton("Send files…", (_, _) => PickAndSendFiles()));
        filesRow.Children.Add(OverlayButton("Get copied files", (_, _) => { if (_overlayOpen) ToggleOverlay(); GetCopiedFiles(); }));
        filesRow.Children.Add(OverlayButton("Received files", (_, _) => OpenReceivedFolder()));
        filesRow.Children.Add(_clipButton);
        _soundButton = OverlayButton("Sound: on", (_, _) => SetSound(_audio == null));
        controlRow.Children.Add(_soundButton);
        panel.Children.Add(Section("Files and clipboard"));
        panel.Children.Add(filesRow);
        panel.Children.Add(new TextBlock
        {
            Text = "Or drag files onto this window. They're saved in Documents\\PcRemote on the other PC.\n" +
                   "To get files from it: copy them there (select them in File Explorer, Ctrl+C), then Get copied files. They're saved in Documents\\PcRemote here.",
            Foreground = Brushes.White, Opacity = 0.6, FontSize = 11, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap, MaxWidth = 420,
        });
        panel.Children.Add(Section("Ctrl+Alt+Del"));
        panel.Children.Add(keysRow);
        panel.Children.Add(new TextBlock
        {
            Text = "Ctrl+Alt+Shift+M opens and closes this menu. While it's open, your mouse and keyboard stay on this PC.",
            Foreground = Brushes.White, Opacity = 0.6, FontSize = 11, Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap, MaxWidth = 420,
        });
        _overlay = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x15, 0x17, 0x1C)),
            CornerRadius = new CornerRadius(0, 0, 12, 12),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Child = panel,
            Visibility = Visibility.Collapsed,
        };
        _tab = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xB0, 0x15, 0x17, 0x1C)),
            CornerRadius = new CornerRadius(0, 0, 8, 8),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Padding = new Thickness(14, 2, 14, 4),
            Cursor = Cursors.Hand,
            Child = new TextBlock { Text = "▾  " + pc.PcName, Foreground = Brushes.White, FontSize = 12 },
            ToolTip = "Menu (Ctrl+Alt+Shift+M)",
        };
        _tab.MouseLeftButtonDown += (_, e) => { e.Handled = true; ToggleOverlay(); };

        _bar = MakeBar(out _barGet, out _barOpen);
        var root = new Grid();
        root.Children.Add(_image);
        root.Children.Add(_tab);
        root.Children.Add(_overlay);
        root.Children.Add(_bar);
        Content = root;

        // ---- mouse
        _image.MouseMove += (_, e) => { if (Controlling) SendPointer(e.GetPosition(_image)); };
        _image.MouseDown += OnMouseDown;
        _image.MouseUp += OnMouseUp;
        _image.MouseWheel += (_, e) => { if (Controlling) _ = _pc.SendAsync(new { t = "w", dx = 0, dy = e.Delta }); };
        _image.MouseEnter += (_, _) => UpdateCursor();

        // ---- files dropped on the window go to the other PC
        AllowDrop = true;
        Drop += (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files) _ = SendFilesAsync(files);
        };

        // ---- the other PC
        _pc.Frame += OnFrame;
        _pc.Message += m => Dispatcher.BeginInvoke(() => OnMessage(m));
        _pc.Closed += reason => Dispatcher.BeginInvoke(() =>
        {
            if (_closing) return;
            MessageBox.Show(this, reason ?? $"The connection to {_pc.PcName} was lost.", "PC Remote");
            Close();
        });

        Loaded += (_, _) =>
        {
            InstallHook();
            WatchClipboard();
            SetClipboardSharing(true);
            SetSound(true);
            ShowMonitors(_pc.Welcome);
            SetLockNote(_pc.Welcome);
            StartScreen();
            new Thread(DecodeLoop) { IsBackground = true, Name = "viewer-decode" }.Start();
            var stats = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            stats.Tick += (_, _) => Tick();
            stats.Start();
        };
        Activated += (_, _) => UpdateCursor();
        Deactivated += (_, _) => ReleaseAllKeys();
        Closed += async (_, _) =>
        {
            _closing = true;
            RemoveHook();
            _audio?.Dispose();
            _incoming?.Dispose(); // half-received files are removed
            ReleaseAllKeys();
            _packetReady.Set();
            await _pc.DisposeAsync();
        };
    }

    private bool Controlling => !_paused && !_overlayOpen && IsActive;

    // ------------------------------------------------------------------ overlay

    private static TextBlock Section(string text) =>
        new() { Text = text.ToUpperInvariant(), Foreground = Brushes.White, Opacity = 0.5, FontSize = 10, Margin = new Thickness(0, 12, 0, 4) };

    private static Button OverlayButton(string text, RoutedEventHandler click)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 6, 0), Padding = new Thickness(10, 4, 10, 4) };
        b.Click += click;
        return b;
    }

    private void ToggleOverlay()
    {
        _overlayOpen = !_overlayOpen;
        _overlay.Visibility = _overlayOpen ? Visibility.Visible : Visibility.Collapsed;
        _tab.Visibility = _overlayOpen ? Visibility.Collapsed : Visibility.Visible;
        if (_overlayOpen) ReleaseAllKeys();
        UpdateCursor();
    }

    private void SetPaused(bool paused)
    {
        _paused = paused;
        _pauseButton.Content = paused ? "Resume control" : "Pause control";
        if (paused) ReleaseAllKeys();
        Title = $"{_pc.PcName} — PC Remote{(paused ? " (watching only)" : "")}";
        UpdateCursor();
    }

    private void UpdateCursor() => _image.Cursor = Controlling ? Cursors.Arrow : Cursors.No;

    private WindowState _restoreState;
    private void ToggleFullScreen()
    {
        if (WindowStyle == WindowStyle.None)
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = _restoreState;
        }
        else
        {
            _restoreState = WindowState;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Normal; // re-maximize so it covers the taskbar
            WindowState = WindowState.Maximized;
        }
    }

    private void ShowMonitors(JsonElement msg)
    {
        if (!msg.TryGetProperty("monitors", out var mons) || mons.ValueKind != JsonValueKind.Array) return;
        _screens.Children.Clear();
        foreach (var m in mons.EnumerateArray())
        {
            if (m.TryGetProperty("phone", out var ph) && ph.ValueKind == JsonValueKind.True) continue;
            int i = m.GetProperty("i").GetInt32();
            bool primary = m.TryGetProperty("primary", out var p) && p.ValueKind == JsonValueKind.True;
            var b = OverlayButton($"Screen {i + 1}{(primary ? " (main)" : "")}", (_, _) => { _monitor = i; StartScreen(); });
            _screens.Children.Add(b);
        }
    }

    private void Tick()
    {
        double mbit = _bytes * 8 / 1e6;
        _status.Text = $"{_frames} fps · {mbit:F1} Mbit/s · {_videoW}×{_videoH}{(_paused ? " · watching only" : "")}{_lockNote}";
        _frames = 0; _bytes = 0;
        // No picture for a while (e.g. joined mid-stream): ask for a full one.
        if (DateTime.UtcNow - _lastPicture > TimeSpan.FromSeconds(2) && DateTime.UtcNow - _lastKfAsk > TimeSpan.FromSeconds(2))
        {
            _lastKfAsk = DateTime.UtcNow;
            _ = _pc.SendAsync(new { t = "kf" });
        }
    }

    // ------------------------------------------------------------------ screen

    private void StartScreen()
    {
        int w = _quality switch { 0 => 1280, 1 => 1920, _ => 2560 };
        int q = _quality switch { 0 => 40, 1 => 60, _ => 80 };
        _ = _pc.SendAsync(new { t = "scr", on = true, mon = _monitor, w, q, fps = 30, vc = new[] { "h264" }, vfps = 60, ptr = false });
    }

    // 1.5.2: the other PC is locked: say whether it can be signed in to from here.
    private string _lockNote = "";
    private void SetLockNote(JsonElement m)
    {
        if (m.ValueKind != JsonValueKind.Object) return;
        bool on = (m.TryGetProperty("on", out var o) || m.TryGetProperty("locked", out o)) && o.ValueKind == JsonValueKind.True;
        bool input = m.TryGetProperty("lockInput", out var li) && li.ValueKind == JsonValueKind.True;
        _lockNote = !on ? "" : input ? " · locked: sign in here" : " · locked (turn on lock-screen control in its PC Remote to sign in from here)";
    }

    private void OnMessage(JsonElement m)
    {
        switch (PcClient.Str(m, "t"))
        {
            case "locked":
                SetLockNote(m);
                break;
            case "scr" when m.TryGetProperty("on", out var on) && on.ValueKind == JsonValueKind.False:
                _status.Text = PcClient.Str(m, "reason");
                break;
            case "scr" when m.TryGetProperty("mon", out var mon) && mon.ValueKind == JsonValueKind.Number:
                _monitor = mon.GetInt32();
                break;
            case "monitors":
                ShowMonitors(m);
                break;
            case "clip" when _shareClipboard:
                _clipFromRemote = PcClient.Str(m, "text");
                try { Clipboard.SetText(_clipFromRemote); } catch { }
                break;
            case "fack" or "fdone":
                _files?.OnMessage(m);
                break;
            // Files copied on the PC being viewed: offer to get them (1.3.7).
            case "clipfiles":
                int copied = Int(m, "n");
                if (copied > 0 && !_getting)
                {
                    var names = m.TryGetProperty("names", out var nm) && nm.ValueKind == JsonValueKind.Array
                        ? nm.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : [];
                    ShowBar(copied == 1 ? $"\"{names.FirstOrDefault()}\" is copied on {_pc.PcName}." : $"{copied} files are copied on {_pc.PcName}.", get: true);
                }
                else if (!_getting && _barOffersGet) HideBar();
                break;
            case "getfiles":
                OnGetFilesAnswer(m);
                break;
            // Files the PC being viewed sends back (its Home › Connected › send icon).
            case "file" or "fchunk" or "fend":
                Incoming.OnMessage(m);
                break;
        }
    }

    private void OnFrame(byte[] data)
    {
        // Sound goes straight to the player (no ack: acks are for pictures).
        if (data.Length > 1 && data[0] == (byte)'A') { _audio?.Add(data); return; }
        lock (_decodeGate)
        {
            _packets.Enqueue(data);
        }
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
                lock (_decodeGate) p = _packets.Count > 0 ? _packets.Dequeue() : null;
                if (p == null || _closing) break;
                try { DecodeOne(p); } catch (Exception ex) { Services.Log.Write($"Viewer: decode failed: {ex.Message}"); }
                _ = _pc.SendAsync(new { t = "ack" });
            }
        }
        _decoder.Dispose();
    }

    private void DecodeOne(byte[] p)
    {
        _bytes += p.Length;
        if (p.Length > 6 && p[0] == (byte)'V')
        {
            int w = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(2)), h = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(4));
            var pic = _decoder.Decode(p, 6, p.Length - 6);
            if (pic == null) return;
            Dispatcher.Invoke(() => Show(pic, w, h));
        }
        else if (p.Length > 2 && p[0] == 0xFF && p[1] == 0xD8)
        {
            // JPEG (older PC Remote, or video unavailable there)
            Dispatcher.Invoke(() =>
            {
                using var ms = new System.IO.MemoryStream(p);
                var img = BitmapFrame.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                _image.Source = img;
                _bitmap = null;
                _videoW = img.PixelWidth; _videoH = img.PixelHeight;
                _frames++;
                _lastPicture = DateTime.UtcNow;
            });
        }
    }

    private void Show(Nv12Frame pic, int w, int h)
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
        _videoW = w; _videoH = h;
        _frames++;
        _lastPicture = DateTime.UtcNow;
    }

    // ------------------------------------------------------------------ sound

    private AudioPlayer? _audio;
    private Button? _soundButton;

    private void SetSound(bool on)
    {
        _audio?.Dispose();
        _audio = null;
        if (on)
        {
            try { _audio = new AudioPlayer(); }
            catch (Exception ex) { Services.Log.Write($"Viewer: no sound output ({ex.Message})"); on = false; }
        }
        if (_soundButton != null) _soundButton.Content = on ? "Sound: on" : "Sound: off";
        _ = _pc.SendAsync(new { t = "audio", on });
    }

    // ------------------------------------------------------------------ clipboard

    private bool _shareClipboard;
    private string? _clipFromRemote;
    private readonly Button _clipButton;

    private void SetClipboardSharing(bool on)
    {
        _shareClipboard = on;
        _clipButton.Content = on ? "Share clipboard: on" : "Share clipboard: off";
        _ = _pc.SendAsync(new { t = "clipsub", on });
    }

    private void WatchClipboard()
    {
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        AddClipboardFormatListener(hwnd);
        HwndSource.FromHwnd(hwnd)?.AddHook((IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
        {
            if (msg == 0x031D && _shareClipboard) // WM_CLIPBOARDUPDATE: copied here → paste there
            {
                try
                {
                    if (Clipboard.ContainsText())
                    {
                        string text = Clipboard.GetText();
                        if (text != _clipFromRemote && text.Length <= 1_000_000) _ = _pc.SendAsync(new { t = "clip", text });
                    }
                }
                catch { }
            }
            return IntPtr.Zero;
        });
    }

    [DllImport("user32.dll")] private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    // ------------------------------------------------------------------ files

    private FileSender? _files;

    private FileReceiver? _incoming;
    private FileReceiver Incoming
    {
        get
        {
            if (_incoming != null) return _incoming;
            _incoming = new FileReceiver(_pc, _pc.PcId, (name, size) => Dispatcher.Invoke(() =>
            {
                string kb = size >= 1 << 20 ? $"{size / (1024.0 * 1024):0.#} MB" : $"{Math.Max(1, size / 1024)} KB";
                var r = MessageBox.Show(this, $"{_pc.PcName} wants to send you \"{name}\" ({kb}).\n\n" +
                        $"Allow {_pc.PcName} to send files to this PC? They're saved in Documents\\PcRemote. You won't be asked again for {_pc.PcName}.",
                        "PC Remote: receive files?", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
                return Task.FromResult(r == MessageBoxResult.Yes);
            }));
            _incoming.Saved += path => Dispatcher.BeginInvoke(() =>
            {
                _status.Text = $"Received {System.IO.Path.GetFileName(path)} (Documents\\PcRemote)";
                if (_getting) { _gotCount++; ShowBar($"Getting files from {_pc.PcName}: {_gotCount} of {_getTotal}…"); }
            });
            return _incoming;
        }
    }

    // ---- Get copied files: the files copied on the other PC come here (Documents\PcRemote).

    private readonly TextBlock _barText = new() { Foreground = Brushes.White, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 520 };
    private readonly Button _barGet, _barOpen;
    private readonly Border _bar;
    private bool _getting, _barOffersGet;
    private int _getTotal, _gotCount;

    private Border MakeBar(out Button get, out Button open)
    {
        get = OverlayButton("Get them", (_, _) => GetCopiedFiles());
        open = OverlayButton("Open folder", (_, _) => OpenReceivedFolder());
        var close = OverlayButton("✕", (_, _) => HideBar());
        close.ToolTip = "Hide";
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(_barText);
        row.Children.Add(get);
        row.Children.Add(open);
        row.Children.Add(close);
        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x15, 0x17, 0x1C)),
            CornerRadius = new CornerRadius(10),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 24),
            Padding = new Thickness(14, 8, 8, 8),
            Child = row,
            Visibility = Visibility.Collapsed,
        };
    }

    private void ShowBar(string text, bool get = false, bool open = false)
    {
        _barText.Text = text;
        _barText.ToolTip = text;
        _barOffersGet = get;
        _barGet.Visibility = get ? Visibility.Visible : Visibility.Collapsed;
        _barOpen.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        _bar.Visibility = Visibility.Visible;
    }

    private void HideBar() { _bar.Visibility = Visibility.Collapsed; _barOffersGet = false; }

    private void GetCopiedFiles()
    {
        if (_getting) return;
        _getting = true;
        ShowBar($"Asking {_pc.PcName} for its copied files…");
        _ = _pc.SendAsync(new { t = "getfiles" });
    }

    private void OnGetFilesAnswer(JsonElement m)
    {
        if (m.TryGetProperty("done", out var d) && d.ValueKind == JsonValueKind.True)
        {
            _getting = false;
            int sent = Int(m, "sent");
            string failed = PcClient.Str(m, "failed");
            ShowBar((sent == 1 ? "Got 1 file" : $"Got {sent} files") + " (Documents\\PcRemote)." +
                    (failed.Length > 0 ? $" Not all arrived: {failed}" : ""), open: sent > 0);
            return;
        }
        string reason = PcClient.Str(m, "reason");
        if (reason.Length > 0) { _getting = false; ShowBar(reason); return; }
        _getTotal = Int(m, "n");
        _gotCount = 0;
        Incoming.Expect(_getTotal); // asked for here: saved without the "receive files?" question
        ShowBar($"Getting files from {_pc.PcName}: 0 of {_getTotal}…");
    }

    private static int Int(JsonElement m, string name) => m.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : 0;

    private static void OpenReceivedFolder()
    {
        System.IO.Directory.CreateDirectory(Services.Transfers.Folder);
        try { System.Diagnostics.Process.Start("explorer.exe", $"\"{Services.Transfers.Folder}\""); } catch { }
    }

    public string PcId => _pc.PcId;

    public void PickAndSendFiles()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = $"Send files to {_pc.PcName}" };
        if (dlg.ShowDialog(this) == true) _ = SendFilesAsync(dlg.FileNames);
    }

    private async Task SendFilesAsync(string[] paths)
    {
        _files ??= new FileSender(_pc);
        foreach (var path in paths.Where(System.IO.File.Exists))
        {
            string name = System.IO.Path.GetFileName(path);
            var progress = new Progress<int>(p => _status.Text = $"Sending {name}: {p}%");
            try
            {
                var r = await _files.SendAsync(path, progress);
                _status.Text = r == null ? $"Sent {name}" : $"Couldn't send {name}: {r}";
            }
            catch (Exception ex) { _status.Text = $"Couldn't send {name}: {ex.Message}"; }
        }
    }

    // ------------------------------------------------------------------ mouse

    private Point _lastSent = new(-1, -1);
    private DateTime _lastMove = DateTime.MinValue;

    private void SendPointer(Point pos, bool force = false)
    {
        if (_image.ActualWidth <= 0 || _image.ActualHeight <= 0) return;
        double x = Math.Clamp(pos.X / _image.ActualWidth, 0, 1), y = Math.Clamp(pos.Y / _image.ActualHeight, 0, 1);
        var now = DateTime.UtcNow;
        if (!force && (now - _lastMove).TotalMilliseconds < 8) return; // ~120 updates a second is plenty
        if (!force && Math.Abs(x - _lastSent.X) < 0.0002 && Math.Abs(y - _lastSent.Y) < 0.0002) return;
        _lastMove = now;
        _lastSent = new Point(x, y);
        _ = _pc.SendAsync(new { t = "a", x, y });
    }

    private static string ButtonName(MouseButton b) => b switch { MouseButton.Right => "r", MouseButton.Middle => "m", _ => "l" };

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!Controlling) return;
        SendPointer(e.GetPosition(_image), force: true);
        _image.CaptureMouse();
        // mods: the modifier keys held on this PC's keyboard right now; the other PC lets go of any other it holds for
        // us (a lost key-up there would otherwise turn a double-click into Alt+double-click = Properties).
        _ = _pc.SendAsync(new { t = "b", b = ButtonName(e.ChangedButton), a = "down", mods = HeldModifiers() });
        e.Handled = true;
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_image.IsMouseCaptured && Mouse.LeftButton == MouseButtonState.Released && Mouse.RightButton == MouseButtonState.Released)
            _image.ReleaseMouseCapture();
        if (_paused) return;
        _ = _pc.SendAsync(new { t = "b", b = ButtonName(e.ChangedButton), a = "up" });
        e.Handled = true;
    }

    // ------------------------------------------------------------------ keyboard

    private readonly HashSet<(int Vk, bool Ext)> _down = [];

    private void SendKey(int vk, bool ext, bool down)
    {
        lock (_down) { if (down) _down.Add((vk, ext)); else _down.Remove((vk, ext)); }
        _ = _pc.SendAsync(new { t = down ? "kd" : "ku", vk, ext });
    }

    private int[] HeldModifiers()
    {
        lock (_down) return _down.Select(k => k.Vk).Where(vk => vk is 0x10 or 0x11 or 0x12 or (>= 0xA0 and <= 0xA5) or 0x5B or 0x5C).ToArray();
    }

    /// <summary>Lets go of every key the other PC thinks is held (on losing focus, pausing, opening the menu).</summary>
    private void ReleaseAllKeys()
    {
        List<(int, bool)> held;
        lock (_down) { held = [.. _down]; _down.Clear(); }
        foreach (var (vk, ext) in held) _ = _pc.SendAsync(new { t = "ku", vk, ext });
    }

    // A low-level keyboard hook, so Win, Alt+Tab, Ctrl+Esc etc. reach the other PC instead of this one.
    private IntPtr _hook;
    private LowLevelKeyboardProc? _proc;
    private bool _menuChordDown;

    private void InstallHook()
    {
        _proc = HookProc;
        _hook = SetWindowsHookEx(13 /* WH_KEYBOARD_LL */, _proc, GetModuleHandle(null), 0);
    }

    private void RemoveHook()
    {
        if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    private IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && IsActive)
        {
            var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            bool down = wParam == 0x100 || wParam == 0x104; // WM_KEYDOWN / WM_SYSKEYDOWN
            bool ext = (k.flags & 1) != 0;
            bool injected = (k.flags & 0x10) != 0;

            // Ctrl+Alt+Shift+M: the menu (never sent to the other PC).
            if (k.vkCode == 0x4D && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift))
            {
                if (down && !_menuChordDown) Dispatcher.BeginInvoke(ToggleOverlay);
                _menuChordDown = down;
                return 1;
            }
            if (!injected && Controlling)
            {
                SendKey((int)k.vkCode, ext, down);
                return 1; // swallowed: this PC doesn't see it
            }
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
}
