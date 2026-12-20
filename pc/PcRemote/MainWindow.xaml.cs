using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PcRemote.Services;
using PcRemote.Services.Remote;
using QRCoder;
using WinForms = System.Windows.Forms;

namespace PcRemote;

public partial class MainWindow : Window
{
    private sealed record DeviceRow(ClientSession Session, string Name, string Summary, string Details, string Icon)
    {
        public UIElement? TrustIcon { get; init; }
        public string TrustTip { get; init; } = "";
        public Visibility TrustVisibility => Session.PhoneId.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        public bool CanReceiveFiles => Session.CanReceiveFiles;
        public Visibility FilesVisibility => Session.CanReceiveFiles ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---- files to a phone (Connected › send icon, or drop files on its row)
    private async void SendFiles_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not DeviceRow row) return;
        var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = $"Send files to {row.Session.DeviceName}" };
        if (dlg.ShowDialog(this) == true) await SendFilesAsync(row.Session, dlg.FileNames);
    }

    private void DeviceRow_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void DeviceRow_Drop(object sender, DragEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not DeviceRow row || e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        await SendFilesAsync(row.Session, paths.Where(File.Exists).ToArray());
    }

    private bool _sendingFiles;

    private async Task SendFilesAsync(ClientSession s, string[] paths)
    {
        if (paths.Length == 0) return;
        if (_sendingFiles) { TransferText.Text = "Already sending: wait for it to finish."; return; }
        _sendingFiles = true;
        int ok = 0;
        try
        {
            for (int i = 0; i < paths.Length; i++)
            {
                string name = Path.GetFileName(paths[i]);
                string count = paths.Length > 1 ? $" ({i + 1} of {paths.Length})" : "";
                TransferText.Text = $"Sending {name}{count} to {s.DeviceName}…";
                var err = await A.Host.SendFileAsync(s, paths[i], new Progress<int>(p => { if (_sendingFiles) TransferText.Text = $"Sending {name}{count} to {s.DeviceName}… {p}%"; }));
                if (err != null) { TransferText.Text = $"{name} wasn't sent: {err}"; return; }
                ok++;
            }
            TransferText.Text = ""; // done: the line goes away; Recent activity keeps the record
            AddActivity(ok == 1 ? $"Sent {Path.GetFileName(paths[0])} to {s.DeviceName}" : $"Sent {ok} files to {s.DeviceName}");
        }
        catch (Exception ex) { TransferText.Text = $"Sending stopped: {ex.Message}"; }
        finally { _sendingFiles = false; }
    }

    // ---- Home › Recent activity (since PC Remote started; newest first)
    public sealed record ActivityItem(string Time, string Text);
    private readonly System.Collections.ObjectModel.ObservableCollection<ActivityItem> _activity = new();
    private readonly Dictionary<ClientSession, string> _knownSessions = new();

    public void AddActivity(string text)
    {
        _activity.Insert(0, new ActivityItem(DateTime.Now.ToString("HH:mm"), text));
        while (_activity.Count > 6) _activity.RemoveAt(_activity.Count - 1);
        NoActivityText.Visibility = Visibility.Collapsed;
        ClearActivityButton.Visibility = Visibility.Visible;
    }

    private void ClearActivity_Click(object sender, RoutedEventArgs e)
    {
        _activity.Clear();
        NoActivityText.Text = "Nothing new since you cleared it.";
        NoActivityText.Visibility = Visibility.Visible;
        ClearActivityButton.Visibility = Visibility.Collapsed;
    }

    private static string HowConnected(ClientSession x) =>
        x.IsRemote ? "Internet" : x.Transport == "Bluetooth" ? "Bluetooth" : "Network";

    // ---- tabs
    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.RadioButton { Tag: string page }) return;
        foreach (var (name, el) in new (string, FrameworkElement?)[] { ("HomePage", HomePage), ("ControlPage", ControlPage), ("UnlockPage", UnlockPage), ("SettingsPage", SettingsPage) })
            if (el != null) el.Visibility = name == page ? Visibility.Visible : Visibility.Collapsed;
    }

    private void GoToTab_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is System.Windows.Controls.RadioButton tab) tab.IsChecked = true;
    }

    /// <summary>Settings › a subject on the left: scroll its heading to the top.</summary>
    private void SettingsNav_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string name || FindName(name) is not FrameworkElement heading) return;
        var y = heading.TransformToAncestor(SettingsContent).Transform(new Point(0, 0)).Y;
        SettingsScroll.ScrollToVerticalOffset(Math.Max(0, y - 4));
    }

    private void DisconnectAll_Click(object sender, RoutedEventArgs e) => A.Host.DisconnectAll();



    private readonly WinForms.NotifyIcon _tray;
    private bool _trayHintShown;
    private App A => App.Current;
    private Viewer.ControlledBar? _controlledBar;

    // ---- shared clipboard with viewers (text)
    private string? _clipFromViewer;

    private void WatchClipboard()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();
        AddClipboardFormatListener(hwnd);
        System.Windows.Interop.HwndSource.FromHwnd(hwnd)?.AddHook((IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
        {
            if (msg == 0x031D && DateTime.UtcNow > _clipIgnoreUntil) // WM_CLIPBOARDUPDATE (not one made for a viewer)
            {
                try
                {
                    if (Clipboard.ContainsText())
                    {
                        string text = Clipboard.GetText();
                        if (text != _clipFromViewer && text.Length <= 1_000_000) _ = A.Host.SendClipboardAsync(text);
                    }
                    // Files copied here (or not any more): viewers offer "Get them" (1.3.7).
                    // A picture: PCs that are this PC's screens fetch it (1.5.1).
                    if (!Clipboard.ContainsFileDropList() && Clipboard.ContainsImage() && A.Host.Sessions.Any(x => x.ScreensMode && x.WantsClipboard)
                        && Clipboard.GetImage() is { } img)
                    {
                        string png = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PcRemote clipboard picture.png");
                        using (var fs = System.IO.File.Create(png))
                        {
                            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(img));
                            enc.Save(fs);
                        }
                        A.Host.ClipboardImagePath = png;
                        _ = A.Host.SendClipboardImageReadyAsync();
                    }
                    var copied = CopiedFilesNow();
                    if (copied.Length > 0 || _copiedAny) _ = A.Host.SendCopiedFilesNoticeAsync(copied);
                    _copiedAny = copied.Length > 0;
                }
                catch { /* clipboard busy */ }
            }
            return IntPtr.Zero;
        });
        A.Host.CopiedFiles = () => Dispatcher.Invoke(CopiedFilesNow);
        A.Host.ClipboardFilesFromViewer = (who, paths, image) => Dispatcher.BeginInvoke(() =>
        {
            _clipIgnoreUntil = DateTime.UtcNow.AddSeconds(1); // not offered back to it
            try
            {
                if (image)
                {
                    var bmp = new System.Windows.Media.Imaging.BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    bmp.UriSource = new Uri(paths[0]);
                    bmp.EndInit();
                    Clipboard.SetImage(bmp);
                    try { System.IO.File.Delete(paths[0]); } catch { }
                }
                else
                {
                    var list = new System.Collections.Specialized.StringCollection();
                    list.AddRange(paths);
                    Clipboard.SetFileDropList(list);
                    _copiedAny = false;
                }
            }
            catch (Exception ex) { Log.Write($"Shared clipboard: {ex.Message}"); }
        });
        A.Host.ClipboardFromViewer = text => Dispatcher.BeginInvoke(() =>
        {
            _clipFromViewer = text;
            try { Clipboard.SetText(text); } catch { }
        });
        // A link or text shared from the phone (its Share menu, or Send to PC): ready to paste here.
        A.Host.TextFromPhone = (who, text) => Dispatcher.BeginInvoke(() =>
        {
            _clipFromViewer = text; // not sent on to viewers as a clipboard change
            try { Clipboard.SetText(text); } catch { }
            bool link = Uri.TryCreate(text.Trim(), UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https");
            _tray?.ShowBalloonTip(4000, "PC Remote", $"{who} sent {(link ? "a link" : "some text")}. It's on the clipboard: press Ctrl+V to paste it.", WinForms.ToolTipIcon.Info);
            AddActivity($"{who} sent {(link ? "a link" : "text")} (copied)");
        });
    }

    private bool _copiedAny;
    private DateTime _clipIgnoreUntil;

    /// <summary>The files and folders on this PC's clipboard (copied in File Explorer); none when it holds something else.</summary>
    private static string[] CopiedFilesNow()
    {
        try { return Clipboard.ContainsFileDropList() ? Clipboard.GetFileDropList().Cast<string>().ToArray() : []; }
        catch { return []; } // clipboard busy
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    public MainWindow()
    {
        InitializeComponent();
        LoadSettingsIntoForm();

        A.Host.SessionsChanged += () => Dispatcher.BeginInvoke(RefreshDevices);
        A.Host.SessionsChanged += () => Dispatcher.BeginInvoke(() => (_controlledBar ??= new Viewer.ControlledBar()).Update(A.Host.Sessions));
        A.Host.Extra.InstallDriver = phone => Dispatcher.Invoke(() => AskAndInstallDriverAsync(phone));
        A.Host.Unlock.Changed += () => Dispatcher.BeginInvoke(RefreshUnlockUi);
        A.Host.Unlock.Changed += () => Dispatcher.BeginInvoke(RenderWhoConnected); // a phone or PC was seen
        ActivityList.ItemsSource = _activity;
        A.Host.Remote.StatusChanged += () => Dispatcher.BeginInvoke(RefreshRemoteStatus);
        A.Host.ApproveDevice = s => Dispatcher.InvokeAsync(() => AskDeviceApproval(s)).Task.Unwrap();
        A.Host.Transfers.AskFirstTime = (s, name, size) => Dispatcher.InvokeAsync(() => AskFilesApproval(s, name, size)).Task.Unwrap();
        A.Host.ApproveFriend = (s, name) => Dispatcher.InvokeAsync(() => AskFriendApproval(s, name)).Task.Unwrap();
        A.Host.ApproveRequest = (s, mode) => Dispatcher.InvokeAsync(() => AskRequest(s, mode)).Task.Unwrap();
        A.Host.AskedToConnect = (id, name, mode) => Dispatcher.BeginInvoke(() => OnAskedToConnect(id, name, mode));
        A.Host.AskOpen = id => Dispatcher.Invoke(() => _askOpenFrom.Contains(id));
        A.Host.FriendsChanged += () => Dispatcher.BeginInvoke(() => { RenderPcLists(); RenderWhoConnected(); });
        WatchClipboard();
        A.Host.Transfers.Saved += (who, path) => Dispatcher.BeginInvoke(() =>
        {
            if (A.Host.Sessions.Any(x => x.DeviceName == who && x.ScreensMode && x.WantsClipboard)) return; // the shared clipboard: no balloon each time
            _tray?.ShowBalloonTip(4000, "PC Remote", $"{who} sent {System.IO.Path.GetFileName(path)} (in Documents\\PcRemote)", WinForms.ToolTipIcon.Info);
            AddActivity($"Received {System.IO.Path.GetFileName(path)} from {who}");
        });
        Loaded += (_, _) => RefreshUnlockUi();
        Loaded += (_, _) => RenderWhoConnected();
        Loaded += (_, _) => _ = OpenPendingLinkAsync();
        Loaded += (_, _) => BuildViewerUi();
        SetUpConnectCode();
        SetUpPhoneView();
        Services.UpdateCheck.Changed += () => Dispatcher.BeginInvoke(ShowUpdate);
        Services.UpdateCheck.Start();

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Open PC Remote", null, (_, _) => ShowFromTray());
        var moveMenu = new WinForms.ToolStripMenuItem("Move a window to the phone screen");
        moveMenu.DropDownItems.Add("(loading)"); // so the arrow shows; filled when opened
        moveMenu.DropDownOpening += (_, _) => FillMoveMenu(moveMenu);
        menu.Items.Add(moveMenu);
        menu.Opening += (_, _) => moveMenu.Enabled = A.Host.Extra.Active.Count > 0;
        menu.Items.Add(new WinForms.ToolStripSeparator());
        if (Services.UpdateCheck.Enabled) menu.Items.Add("Check for updates", null, async (_, _) => await CheckForUpdatesNowAsync());
        menu.Items.Add("Exit", null, async (_, _) => { _tray!.Visible = false; await A.ExitAppAsync(); });
        _tray = new WinForms.NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = "PC Remote",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _tray.DoubleClick += (_, _) => ShowFromTray();

        // Ctrl+Alt+P: send the active window to the phone screen, or back if it's already there.
        // The window handle exists even while the window stays hidden in the tray.
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        HwndSource.FromHwnd(hwnd).AddHook(WndProc);
        _hotkeyRegistered = RegisterHotKey(hwnd, HotkeyId, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)'P');

        // Switched Wi-Fi / plugged a cable / joined a hotspot: update the address and QR codes by itself.
        var netTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        netTimer.Tick += (_, _) => { netTimer.Stop(); RefreshStatus(); };
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += (_, _) =>
            Dispatcher.BeginInvoke(() => { netTimer.Stop(); netTimer.Start(); });

        RefreshDevices();
    }

    // -------------------------------------------------------- extra screen

    private const int HotkeyId = 0x5052, WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_NOREPEAT = 0x4000;
    private bool _hotkeyRegistered;

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            ToggleForegroundWindow();
        }
        return IntPtr.Zero;
    }

    private void ToggleForegroundWindow()
    {
        var phone = A.Host.Extra.AnyPhoneMonitor();
        if (phone == null)
        {
            _tray.ShowBalloonTip(3000, "No phone screen", "Turn on Extra screen in the PC Remote app on your phone first.", WinForms.ToolTipIcon.Info);
            return;
        }
        var h = WindowMover.Foreground();
        if (A.Host.Extra.IsPhoneScreen(WindowMover.MonitorDeviceOf(h))) WindowMover.SendBack(h);
        else WindowMover.MoveTo(h, phone);
    }

    // ------------------------------------------------------------ updates

    private bool _updating;

    private void ShowUpdate()
    {
        var r = Services.UpdateCheck.Available;
        if (r == null || _updating) return;
        UpdateButton.Content = $"Update to {r.Version}";
        UpdateButton.ToolTip = $"PC Remote {r.Version} is out (this is {Services.UpdateCheck.Current.ToString(3)}). Phones get app {r.PhoneVersion}.";
        UpdateButton.Visibility = Visibility.Visible;
        _tray?.ShowBalloonTip(5000, "PC Remote", $"Version {r.Version} is available. Open PC Remote and click Update.", WinForms.ToolTipIcon.Info);
    }

    private async Task CheckForUpdatesNowAsync()
    {
        try
        {
            var r = await Services.UpdateCheck.CheckAsync();
            if (r == null)
                MessageBox.Show($"PC Remote is up to date ({Services.UpdateCheck.Current.ToString(3)}).", "PC Remote");
            else { ShowFromTray(); ShowUpdate(); }
        }
        catch (Exception ex) { MessageBox.Show($"Couldn't check for updates: {ex.Message}", "PC Remote"); }
    }

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        var r = Services.UpdateCheck.Available;
        if (r == null || _updating) return;
        if (!Services.UpdateCheck.CanInstall)
        {
            // A portable copy (not the installed one): get the new file from the releases page.
            Process.Start(new ProcessStartInfo(Services.UpdateCheck.ReleasesPage) { UseShellExecute = true });
            return;
        }
        if (MessageBox.Show(this, $"Update PC Remote to {r.Version}?\n\nIt downloads the new version, closes PC Remote (connected phones " +
                "disconnect for a moment) and starts the new one. Your settings and trusted phones stay.", "Update PC Remote",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        _updating = true;
        UpdateButton.IsEnabled = false;
        try
        {
            var path = await Services.UpdateCheck.DownloadAsync(r, new Progress<int>(p => UpdateButton.Content = p >= 0 ? $"Downloading {p}%" : "Downloading…"));
            UpdateButton.Content = "Installing…";
            Services.UpdateCheck.StartInstall(path);
            if (_tray != null) _tray.Visible = false;
            await A.ExitAppAsync();
        }
        catch (Exception ex)
        {
            _updating = false;
            UpdateButton.IsEnabled = true;
            UpdateButton.Content = $"Update to {r.Version}";
            MessageBox.Show(this, $"The update didn't work: {ex.Message}", "PC Remote");
        }
    }

    private void FillMoveMenu(WinForms.ToolStripMenuItem menu)
    {
        menu.DropDownItems.Clear();
        var phone = A.Host.Extra.AnyPhoneMonitor();
        if (phone == null) return;
        foreach (var w in WindowMover.ListWindows().OrderBy(w => w.App).Take(40))
        {
            bool onPhone = A.Host.Extra.IsPhoneScreen(w.MonitorDevice);
            string title = w.Title.Length > 60 ? w.Title[..57] + "…" : w.Title;
            var item = new WinForms.ToolStripMenuItem(title) { Checked = onPhone, ToolTipText = onPhone ? "On the phone — click to bring it back" : w.App };
            var handle = new IntPtr(w.Handle);
            item.Click += (_, _) =>
            {
                var target = A.Host.Extra.AnyPhoneMonitor();
                if (onPhone) WindowMover.SendBack(handle);
                else if (target != null) WindowMover.MoveTo(handle, target);
            };
            menu.DropDownItems.Add(item);
        }
        if (menu.DropDownItems.Count == 0) menu.DropDownItems.Add(new WinForms.ToolStripMenuItem("No windows open") { Enabled = false });
    }

    private bool _installing;

    private async Task<bool> AskAndInstallDriverAsync(string phoneName)
    {
        if (_installing) return false;
        ShowFromTray();
        var answer = MessageBox.Show(this,
            $"{phoneName} wants to be used as an extra screen.\n\n" +
            "This needs a virtual display driver (the free, signed Parsec Virtual Display Driver). It's a one-time install, " +
            "and Windows will ask for admin permission.\n\nInstall it now?",
            "PC Remote — extra screen", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return false;
        return await InstallDriverAsync();
    }

    private async Task<bool> InstallDriverAsync()
    {
        _installing = true;
        InstallDriverButton.IsEnabled = false;
        try
        {
            await VirtualDisplay.InstallAsync(new Progress<string>(s => ExtraDriverText.Text = s));
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"The display driver wasn't installed.\n\n{ex.Message}", "PC Remote");
            return false;
        }
        finally
        {
            _installing = false;
            RefreshStatus();
        }
    }

    private async void InstallDriver_Click(object sender, RoutedEventArgs e) => await InstallDriverAsync();

    // ------------------------------------------------------------- settings

    private void LoadSettingsIntoForm()
    {
        var s = A.Settings;
        NameBox.Text = s.PcName;
        ShowSavedPassword();
        ScreenViewCheck.IsChecked = s.AllowScreenView;
        BluetoothCheck.IsChecked = s.BluetoothEnabled;
        ExtraScreenCheck.IsChecked = s.AllowExtraScreen;
        RemoteAccessCheck.IsChecked = s.RemoteAccessEnabled;
        RefreshRemoteStatus();
        (s.MaxPhones switch { 1 => Max1Radio, 2 => Max2Radio, 3 => Max3Radio, _ => MaxNoneRadio }).IsChecked = true;
        TakeOverIdleCheck.IsChecked = s.TakeOverIdle;
        StartMinimizedCheck.IsChecked = s.StartMinimized;
        (s.ScreensEdge switch { "left" => EdgeLeftRadio, "right" => EdgeRightRadio, _ => EdgeOffRadio }).IsChecked = true;
        ScreensClipboardCheck.IsChecked = s.ScreensClipboard;
        (s.ScreensPicture switch { "performance" => PicPerfRadio, "quality" => PicQualityRadio, _ => PicBalancedRadio }).IsChecked = true;
        AdminModeCheck.IsChecked = Installer.AdminMode.Enabled;
        PortBox.Text = s.Port.ToString();
        BleSilentBox.Text = s.BluetoothSilentSeconds.ToString();
        IosUrlBox.Text = s.IosInstallUrl;
        HeaderName.Text = s.PcName;
        UpdatePasswordHint();
    }

    private void UpdatePasswordHint()
    {
        bool has = A.Settings.HasPassword;
        PasswordHint.Text = has
            ? "Password protected. Phones need this password (or the QR code) to connect. Edit it and Save to change it."
            : "No password: anyone on your network who can see the app can connect. Phones that scan the QR code never need it.";
        RemovePasswordButton.IsEnabled = has;
        PeekPasswordButton.IsEnabled = has || PasswordBox.Password.Length > 0;
    }

    // Shown when a password was saved by an older version, which kept only a check value (nothing to show).
    private const string LegacyMask = "**********";
    private bool _passwordIsMask;

    /// <summary>Puts the saved password in the (masked) box, so it's visible that one is set.</summary>
    private void ShowSavedPassword()
    {
        var s = A.Settings;
        string? pw = s.GetPassword();
        _passwordIsMask = pw == null && s.HasPassword;
        SetPasswordText(pw ?? (_passwordIsMask ? LegacyMask : ""));
        SetPeek(false);
        UpdatePasswordHint();
    }

    private string PasswordText => PasswordPeekBox.Visibility == Visibility.Visible ? PasswordPeekBox.Text : PasswordBox.Password;

    private void SetPasswordText(string text)
    {
        PasswordBox.Password = text;
        PasswordPeekBox.Text = text;
    }

    private void SetPeek(bool show)
    {
        if (show) PasswordPeekBox.Text = _passwordIsMask && PasswordBox.Password == LegacyMask
            ? "(saved by an older version: type it again to see it)" : PasswordBox.Password;
        else if (PasswordPeekBox.Visibility == Visibility.Visible && !PasswordPeekBox.Text.StartsWith("(saved by"))
            PasswordBox.Password = PasswordPeekBox.Text;
        PasswordPeekBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        PasswordBox.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        PeekPasswordButton.Content = show ? "" : ""; // eye with slash / eye
    }

    private void PeekPassword_Click(object sender, RoutedEventArgs e) => SetPeek(PasswordPeekBox.Visibility != Visibility.Visible);

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        var s = A.Settings;
        string name = NameBox.Text.Trim();
        if (name.Length == 0) { MessageBox.Show(this, "Give your PC a name.", "PC Remote"); return; }
        if (!int.TryParse(PortBox.Text, out int port) || port is < 1024 or > 65535)
        {
            MessageBox.Show(this, "The port must be a number between 1024 and 65535.", "PC Remote");
            return;
        }

        if (!int.TryParse(BleSilentBox.Text, out int silent) || silent is < 10 or > 600)
        {
            MessageBox.Show(this, "Bluetooth: disconnect a silent phone after must be a number of seconds between 10 and 600.", "PC Remote");
            return;
        }

        bool portChanged = port != s.Port;
        bool btChanged = BluetoothCheck.IsChecked == true != s.BluetoothEnabled;

        s.PcName = name;
        string typed = PasswordText;
        bool untouchedMask = _passwordIsMask && (typed == LegacyMask || typed.StartsWith("(saved by"));
        if (!untouchedMask && typed.Length > 0 && typed != s.GetPassword()) s.SetPassword(typed);
        s.AllowScreenView = ScreenViewCheck.IsChecked == true;
        s.BluetoothEnabled = BluetoothCheck.IsChecked == true;
        s.BluetoothSilentSeconds = silent;
        s.AllowExtraScreen = ExtraScreenCheck.IsChecked == true;
        s.MaxPhones = Max1Radio.IsChecked == true ? 1 : Max2Radio.IsChecked == true ? 2 : Max3Radio.IsChecked == true ? 3 : 0;
        s.TakeOverIdle = TakeOverIdleCheck.IsChecked == true;
        if (!s.AllowExtraScreen) await A.Host.Extra.DisableAllAsync();
        s.StartMinimized = StartMinimizedCheck.IsChecked == true;
        string edge = EdgeLeftRadio.IsChecked == true ? "left" : EdgeRightRadio.IsChecked == true ? "right" : "";
        string picture = PicPerfRadio.IsChecked == true ? "performance" : PicQualityRadio.IsChecked == true ? "quality" : "balanced";
        bool edgeChanged = edge != s.ScreensEdge, pictureChanged = picture != s.ScreensPicture, clipChanged = (ScreensClipboardCheck.IsChecked == true) != s.ScreensClipboard;
        s.ScreensEdge = edge;
        s.ScreensPicture = picture;
        s.ScreensClipboard = ScreensClipboardCheck.IsChecked == true;
        // Being another PC's screens now: the change works right away.
        if (Viewer.ScreensSession.Current is { } screens)
        {
            if (edgeChanged) screens.SetEdge(edge);
            if (pictureChanged) screens.SetPicture(picture);
            if (clipChanged) screens.SetClipboard(s.ScreensClipboard);
        }
        s.Port = port;
        s.IosInstallUrl = IosUrlBox.Text.Trim();
        s.Save();

        ShowSavedPassword();
        HeaderName.Text = s.PcName;

        if (portChanged) { A.Host.DisconnectAll(); await A.Web.StopAsync(); await A.Web.StartAsync(); }
        if (portChanged && s.RemoteAccessEnabled) A.Host.Remote.Configure(true); // the router port follows
        if (btChanged)
        {
            if (s.BluetoothEnabled) await A.Ble.StartAsync(); else A.Ble.Stop();
        }

        bool admin = AdminModeCheck.IsChecked == true;
        if (admin != Installer.AdminMode.Enabled)
        {
            try
            {
                await Installer.AdminMode.SetAsync(admin);
                if (admin && !Installer.AdminMode.IsElevated &&
                    MessageBox.Show(this, "Done. Restart PC Remote as administrator now?", "PC Remote", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                {
                    await A.ExitAppAsync(startAdminTask: true);
                    return;
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "PC Remote");
                AdminModeCheck.IsChecked = Installer.AdminMode.Enabled;
            }
        }

        RefreshStatus();
        SavedText.Text = "Saved";
        await Task.Delay(2000);
        SavedText.Text = "";
    }

    private void RemovePassword_Click(object sender, RoutedEventArgs e)
    {
        A.Settings.SetPassword(null);
        A.Settings.Save();
        ShowSavedPassword();
        RefreshStatus();
    }

    private void QrMode_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) RefreshStatus(); // also fires while the XAML is still loading
    }

    /// <summary>Home: the big square is the Connect QR code (Network / Bluetooth), a 6-digit code, or "Get the app".</summary>
    private void ApplyQrMode()
    {
        bool app = GetAppRadio.IsChecked == true;
        bool bt = BtModeRadio.IsChecked == true;
        bool code = CodeModeRadio.IsChecked == true;
        ConnectTitle.Text = app ? "Get the app" : "Connect to this PC";
        ConnectQr.Visibility = NewCodeButton.Visibility = app || code ? Visibility.Collapsed : Visibility.Visible;
        ConnectHint.Visibility = app ? Visibility.Collapsed : Visibility.Visible;
        InstallQr.Visibility = InstallHint.Visibility = InstallUrlText.Visibility = app ? Visibility.Visible : Visibility.Collapsed;
        AddressText.Visibility = app || bt || code ? Visibility.Collapsed : Visibility.Visible;
        ApkMissingText.Visibility = app && ApkMissingText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        CodeArea.Visibility = code ? Visibility.Visible : Visibility.Collapsed;
        if (code)
            ConnectHint.Text = "On your phone: open PC Remote and tap Enter a code. On another PC: Control a PC › Or a code. " +
                               (A.Host.Remote.Enabled
                                   ? "Works from any network with internet. "
                                   : "Works on this PC's network (turn on Access from anywhere to use it from other networks too). ") +
                               "You're asked here to allow the device.";
        RefreshCodeUi();
    }

    // ---- Code tab: a 6-digit code, like Quick Assist (Services/Remote/ConnectCode.cs)
    private ConnectCode _code = null!;
    private readonly System.Windows.Threading.DispatcherTimer _codeTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    private void SetUpConnectCode()
    {
        string mp = A.Settings.RemoteMeetingPoint.Length > 0 ? A.Settings.RemoteMeetingPoint : RemoteAccess.DefaultMeetingPoint;
        // The link it hands out is the QR code's (dotted addresses: it never goes through a chat app).
        _code = new ConnectCode(() => Dispatcher.Invoke(() => ConnectUri(WebServer.GetLocalIPv4(), bt: false)), mp);
        _code.Ended += used => Dispatcher.BeginInvoke(() =>
        {
            if (used is { } u) AddActivity($"{(u.Name.Length > 0 ? u.Name : u.Kind == "pc" ? "A PC" : "A phone")} used the connect code");
            RefreshCodeUi();
        });
        _codeTimer.Tick += (_, _) => RefreshCodeUi();
        // Tests (tests/pc/code.mjs): start with a known code.
        if (Services.RemoteHost.TestSwitch("PCREMOTE_TEST_CODE") is { Length: 6 } test) _code.Start(test);
    }

    private void RefreshCodeUi()
    {
        if (_code == null) return;
        string? code = _code.Code;
        CodeBlank.Visibility = code == null ? Visibility.Visible : Visibility.Collapsed;
        CodeLive.Visibility = code == null ? Visibility.Collapsed : Visibility.Visible;
        CodeButtons.Visibility = code != null && CodeModeRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (code == null) { _codeTimer.Stop(); return; }
        CodeText.Text = $"{code[..3]} {code[3..]}";
        var left = _code.ExpiresAt - DateTime.UtcNow;
        if (left < TimeSpan.Zero) left = TimeSpan.Zero;
        CodeTimeText.Text = $"{(int)left.TotalMinutes}:{left.Seconds:00} left · works once";
        if (!_codeTimer.IsEnabled) _codeTimer.Start();
    }

    private void GenerateCode_Click(object sender, RoutedEventArgs e)
    {
        _code.Start();
        RefreshCodeUi();
    }

    private void ShowCodeTab_Click(object sender, RoutedEventArgs e)
    {
        HomeTab.IsChecked = true;
        CodeModeRadio.IsChecked = true;
    }

    private void HideCode_Click(object sender, RoutedEventArgs e)
    {
        _code.Stop();
        RefreshCodeUi();
    }

    private void NewCode_Click(object sender, RoutedEventArgs e)
    {
        A.Host.RegeneratePairToken();
        RefreshStatus();
    }

    // ---------------------------------------------------------------- status

    public void RefreshStatus()
    {
        var s = A.Settings;
        var ips = WebServer.GetLocalIPv4();
        var hotspot = Hotspot.Address();
        var netIps = ips.Where(ip => ip != hotspot).ToList(); // the normal network (the hotspot has its own line)
        string mainIp = netIps.FirstOrDefault() ?? "127.0.0.1";

        var green = (Brush)FindResource("OkDot");
        var amber = (Brush)FindResource("WarnDot");
        var grey = (Brush)FindResource("Muted");

        var sessions = A.Host.Sessions;
        string Kind(ClientSession x) => x.Transport == "Bluetooth" ? "bt" : Hotspot.IsOnHotspot(x.Address, hotspot) ? "hotspot" : "net";
        int netPhones = sessions.Count(x => Kind(x) == "net");
        int hotPhones = sessions.Count(x => Kind(x) == "hotspot");
        int btPhones = sessions.Count(x => Kind(x) == "bt");
        // Never throws: a phone can leave between counting and naming it.
        string Who(int n, string kind) => n == 1 ? sessions.FirstOrDefault(x => Kind(x) == kind)?.DeviceName ?? "1 phone" : $"{n} phones";

        if (A.Web.Running)
        {
            WifiDot.Fill = netIps.Count > 0 ? green : amber;
            WifiStatus.Text = netPhones > 0 ? $"Network: connected ({Who(netPhones, "net")})"
                : netIps.Count > 0 ? $"Network: ready on {mainIp}:{A.Web.Port}"
                : "Network: not connected to a network";
            NetworkItem.ToolTip = (netIps.Count > 0 ? $"This PC: {string.Join(", ", netIps.Select(ip => $"{ip}:{A.Web.Port}"))}\n" : "")
                + "Click for the hotspot (when phones can't reach this PC on this network, like work Wi-Fi).";
        }
        else
        {
            WifiDot.Fill = amber;
            WifiStatus.Text = $"Network: {A.Web.Error ?? "starting…"}";
        }

        // This PC's own hotspot: its own line while it's on (or being turned on/off from here).
        HotspotItem.Visibility = hotspot != null || _hotspotBusy != null ? Visibility.Visible : Visibility.Collapsed;
        HotspotDot.Fill = hotspot != null && A.Web.Running ? green : amber;
        HotspotStatus.Text = _hotspotBusy != null ? $"Hotspot: {_hotspotBusy}"
            : hotPhones > 0 ? $"Hotspot: connected ({Who(hotPhones, "hotspot")})"
            : $"Hotspot: ready on {hotspot}:{A.Web.Port}";
        HotspotItem.ToolTip = "Phones join this PC's hotspot (Wi-Fi name and password in Hotspot settings). Click to turn it off or open its settings.";

        BtDot.Fill = A.Ble.Running ? green : s.BluetoothEnabled ? amber : grey;
        BtStatus.Text = btPhones > 0 && A.Ble.Running ? $"Bluetooth: connected ({Who(btPhones, "bt")})" : $"Bluetooth: {A.Ble.Status}";
        BtStatus.ToolTip = A.Ble.Status;

        bool admin = AdminCheck.IsElevated;
        AdminStatus.Text = admin ? "Running as administrator." : "Not running as administrator: apps like Task Manager can't be controlled from the phone.";
        RestartAdminButton.Visibility = admin ? Visibility.Collapsed : Visibility.Visible;

        if (!_installing)
        {
            bool driver = VirtualDisplay.IsDriverInstalled();
            ExtraDriverText.Text = driver
                ? $"Ready. Move windows to a phone with Ctrl+Alt+P{(_hotkeyRegistered ? "" : " (shortcut unavailable: another app uses it)")} or the tray menu."
                : "Needs a one-time display driver install (asked when a phone first turns it on).";
            InstallDriverButton.Visibility = driver ? Visibility.Collapsed : Visibility.Visible;
            InstallDriverButton.IsEnabled = true;
        }

        UpdateConnectQr(ips);
        UpdateInstallQr(ips);
        ApplyQrMode();
    }

    /// <summary>"Connect a phone" code: everything the phone needs, plus a pairing token so it skips the password.</summary>
    private void UpdateConnectQr(List<string> ips)
    {
        var s = A.Settings;
        BtModeRadio.IsEnabled = A.Ble.Running;
        BtModeRadio.ToolTip = A.Ble.Running ? null : $"Bluetooth: {A.Ble.Status}";
        if (!A.Ble.Running && BtModeRadio.IsChecked == true) WifiModeRadio.IsChecked = true;
        bool bt = BtModeRadio.IsChecked == true;

        // fp = this PC's identity-key fingerprint: the phone pins it, so another device can't pretend to be this PC.
        // rk = the internet link key, only while "Allow access over the internet" is on.
        ConnectQr.Source = MakeQr(ConnectUri(ips, bt));
        ConnectHint.Text = bt
            ? "Open PC Remote on your phone, tap Scan QR and point it here. The phone connects over Bluetooth, so keep it near this PC. Scanning skips the password. (Screen view works over Bluetooth too, but slowly.)"
            : Hotspot.Address() != null
                ? "Open PC Remote on your phone, tap Scan QR and point it here. The phone's Wi-Fi must be on this PC's hotspot or on the same network as this PC. Scanning skips the password."
                : "Open PC Remote on your phone, tap Scan QR and point it here. The phone's Wi-Fi must be on the same network as this PC (it's fine if the PC uses a cable). Scanning skips the password.";
        // One address (the one the phone tries first); the code also carries the others, listed in the tooltip.
        AddressText.Text = bt || ips.Count == 0 ? "" : $"{ips[0]}:{s.Port}";
        AddressText.ToolTip = !bt && ips.Count > 1
            ? "The phone tries this address first, then: " + string.Join(", ", ips.Skip(1).Take(3).Select(ip => $"{ip}:{s.Port}"))
            : null;
    }

    /// <summary>What the Connect code holds (also sent as a link by "Send to a phone").</summary>
    private string ConnectUri(List<string> ips, bool bt, bool chat = false)
    {
        var s = A.Settings;
        string common = $"pcremote://connect?n={Uri.EscapeDataString(s.PcName)}&id={s.DeviceId}&tk={A.Host.PairToken}&fp={IdentityKey.Fingerprint}"
                        + (A.Host.Remote.Enabled ? $"&rk={s.RemoteKey}" : "");
        // In a link for chat apps the addresses are written without dots (ac1c00d1 = 172.28.0.209): WhatsApp & co.
        // turn a dotted address inside the link into a web link of its own. The QR code keeps the dotted form.
        var hosts = ips.Take(4).Select(ip => chat ? LinkHandler.PackAddress(ip) : ip);
        return bt ? $"{common}&via=bt" : $"{common}&via=wifi&h={string.Join(",", hosts)}&p={s.Port}";
    }

    /// <summary>"Get the app" code: the install page this PC serves.</summary>
    private void UpdateInstallQr(List<string> ips)
    {
        var s = A.Settings;
        string mainIp = ips.FirstOrDefault() ?? "127.0.0.1";
        string installUrl = $"http://{mainIp}:{s.Port}/install";
        InstallQr.Source = MakeQr(installUrl);
        InstallUrlText.Text = installUrl;
        ApkMissingText.Text = WebServer.HasApk
            ? ""
            : "The Android app hasn't been built into this PC app yet, so this page can't offer a download.";
    }

    private void RefreshDevices()
    {
        RenderHomePcs();
        // A PC showing this PC's screens has one connection per screen: one row for it (1.4.0).
        var all = A.Host.Sessions.ToList();
        var rows = all.Where(x => x.CompanionOf == null)
            .OrderBy(x => x.ConnectedAt)
            .Select(x =>
            {
                int screens = all.Count(y => (y == x || y.CompanionOf == x) && A.Host.Extra.MonitorFor(y) != null);
                bool extra = screens > 0;
                var details = new List<string>
                {
                    x.DeviceName,
                    $"Connected over {(x.Transport != "Wi-Fi" ? "Bluetooth" : Hotspot.IsOnHotspot(x.Address, Hotspot.Address()) ? "this PC's hotspot" : "the network")}",
                };
                if (x.Address.Length > 0) details.Add(x.Transport == "Bluetooth" ? $"Bluetooth address: {x.Address}" : $"IP address: {x.Address}");
                if (extra) details.Add(screens > 1 ? $"Being used as {screens} extra screens" : "Being used as an extra screen");
                details.Add($"Connected since {x.ConnectedAt:t}");
                string how = HowConnected(x);
                string icon = how == "Bluetooth" ? "\uE702" : how == "Internet" ? "\uE774" : "\uE839"; // Bluetooth / globe / network
                var (trustIcon, trustTip) = TrustLook(Known(x.PhoneId), x.DeviceName);
                return new DeviceRow(x, x.DeviceName, how + (screens > 1 ? $" · {screens} extra screens" : extra ? " · extra screen" : ""), string.Join("\n", details), icon)
                    { TrustIcon = trustIcon, TrustTip = trustTip };
            })
            .ToList();
        DevicesList.ItemsSource = rows;
        NoDevicesText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DisconnectAllButton.Visibility = rows.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        var now = A.Host.Sessions.Where(x => x.CompanionOf == null).ToList();
        foreach (var x in now.Where(x => !_knownSessions.ContainsKey(x)))
            AddActivity($"{x.DeviceName} connected ({HowConnected(x).ToLowerInvariant()})");
        foreach (var (x, name) in _knownSessions.Where(k => !now.Contains(k.Key)).ToList())
            AddActivity($"{name} disconnected");
        _knownSessions.Clear();
        foreach (var x in now) _knownSessions[x] = x.DeviceName;
        RenderWhoConnected(); // "Connected now"
        _tray.Text = rows.Count == 0 ? "PC Remote" : $"PC Remote — {rows.Count} connected";
        UpdateTrayDot();
        RefreshStatus();
    }

    private void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is DeviceRow row) row.Session.Close();
    }

    // Top "Refresh network": re-check the network, then redraw everything. The per-code buttons redraw one code.
    private void RefreshNetwork_Click(object sender, RoutedEventArgs e) => RefreshStatus();

    // ------------------------------------------------------------- hotspot

    private string? _hotspotBusy; // "turning on…" / "turning off…" while Windows works on it

    private void NetworkItem_Click(object sender, MouseButtonEventArgs e) =>
        ShowHotspotMenu(NetworkItem, Hotspot.Address() == null ? "Turn hotspot on" : null);

    private void HotspotItem_Click(object sender, MouseButtonEventArgs e) =>
        ShowHotspotMenu(HotspotItem, _hotspotBusy == null && Hotspot.Address() != null ? "Turn hotspot off" : null);

    private void ShowHotspotMenu(FrameworkElement at, string? toggle)
    {
        var menu = new ContextMenu { PlacementTarget = at, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };
        if (toggle != null && _hotspotBusy == null)
        {
            var t = new MenuItem { Header = toggle };
            t.Click += async (_, _) => await SetHotspotAsync(toggle == "Turn hotspot on");
            menu.Items.Add(t);
        }
        var settings = new MenuItem { Header = "Hotspot settings" };
        settings.Click += (_, _) => Hotspot.OpenSettings();
        menu.Items.Add(settings);
        menu.IsOpen = true;
    }

    private async Task SetHotspotAsync(bool on)
    {
        _hotspotBusy = on ? "turning on…" : "turning off…";
        RefreshStatus();
        string? error = await Hotspot.SetAsync(on);
        // Windows can take a moment to give the hotspot its address.
        for (int i = 0; error == null && i < 20 && (Hotspot.Address() != null) != on; i++) await Task.Delay(500);
        _hotspotBusy = null;
        RefreshStatus();
        if (error != null && on)
        {
            // Couldn't do it from here (blocked by IT, Wi-Fi card can't…): Windows' own page shows why and has its switch.
            if (ChoiceWindow.Ask(this, "Couldn't turn the hotspot on", error + " You can try in Windows' Mobile hotspot settings.",
                    "Close", "Open hotspot settings") == 1)
                Hotspot.OpenSettings();
        }
        else if (error != null)
            ChoiceWindow.Ask(this, "Couldn't turn the hotspot off", error, "OK");
    }

    // ------------------------------------------------------- internet access

    private void RefreshRemoteStatus()
    {
        UpdateMyPhoneButtons(); // "Send to my phone" depends on access from anywhere
        bool on = A.Settings.RemoteAccessEnabled;
        RemoteStatusText.Text = on ? A.Host.Remote.Status : "Off. Phones connect on the same Wi-Fi or over Bluetooth.";
        RemoteStatusText.Foreground = (System.Windows.Media.Brush)FindResource(on ? (A.Host.Remote.Reachable ? "Ok" : "Warn") : "Muted");
        RemoteStatusBox.Background = (System.Windows.Media.Brush)FindResource(on ? (A.Host.Remote.Reachable ? "OkBg" : "WarnBg") : "Field");
        // Home › PCs header (1.5.0): one line.
        // 1.5.3: say whether it's still being checked or the check found a problem (the tooltip says what).
        RemoteSummaryText.Text = !on ? "From anywhere: off"
            : A.Host.Remote.Reachable ? "From anywhere: on"
            : A.Host.Remote.Status == "Starting…" ? "From anywhere: on, checking…"
            : "From anywhere: on, can't be reached (hover for why)";
        RemoteSummaryText.ToolTip = on ? (A.Host.Remote.Reachable ? "Your phone and invited PCs can reach this PC from anywhere." : A.Host.Remote.Status)
                                       : "Reach this PC when you're away from home (Control a PC › Let others reach this PC).";
        RemoteSummaryLink.Content = on ? "Invite a PC" : "Set up";
        RemoteButtons.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        RemoteAccessCheck.IsChecked = on;
        if (!on) HideInviteLink();
    }

    /// <summary>The switch applies right away (no Save needed).</summary>
    private void RemoteAccess_Click(object sender, RoutedEventArgs e)
    {
        bool on = RemoteAccessCheck.IsChecked == true;
        A.Host.Remote.Configure(on);
        if (!on) foreach (var x in A.Host.Sessions.Where(x => x.IsRemote)) x.Close();
        else _ = A.Host.ShareLinkKeysAsync();
        HideInviteLink();
        RefreshRemoteStatus();
        UpdateConnectQr(WebServer.GetLocalIPv4()); // the code now carries (or drops) the link key
    }

    private string InviteLink
    {
        get
        {
            var s = A.Settings;
            return $"pcremote://join?n={Uri.EscapeDataString(s.PcName)}&id={s.DeviceId}&fp={IdentityKey.Fingerprint}&rk={s.RemoteKey}";
        }
    }

    /// <summary>Shows the invite link (only on request, never by itself).</summary>
    private void RemoteInvite_Click(object sender, RoutedEventArgs e)
    {
        RemoteLinkBox.Text = InviteLink;
        RemoteLinkRow.Visibility = RemoteLinkHint.Visibility = Visibility.Visible;
        RemoteLinkBox.Focus();
        RemoteLinkBox.SelectAll();
    }

    private void RemoteCopyLink_Click(object sender, RoutedEventArgs e)
    {
        // Chat apps (WhatsApp…) don't make pcremote:// links tappable, so the message says what to do with it.
        try { Clipboard.SetText(LinkMessage(RemoteLinkBox.Text, forPc: true)); } catch { }
    }

    // ---- Home: the Connect code as a tappable link (works like scanning it)
    private string PhoneLink => ConnectUri(WebServer.GetLocalIPv4(), bt: false, chat: true);

    /// <summary>A link as a message to paste into WhatsApp, mail…: pcremote:// links aren't tappable there, so it
    /// says how to use it (the phone app offers to connect when opened with it copied; PCs paste it).</summary>
    private string LinkMessage(string link, bool forPc) => !link.StartsWith("pcremote://") ? link : forPc
        ? $"Control {A.Settings.PcName} with PC Remote: copy this whole message, then in PC Remote on your PC open Control a PC and paste it.\n\n{link}"
        : $"Connect to {A.Settings.PcName} with PC Remote: copy this whole message, then open PC Remote on your phone (it offers to connect), or tap the link if it opens.\n\n{link}";

    private void CopyPhoneLink_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(LinkMessage(PhoneLink, forPc: false)); } catch { }
        Flash((System.Windows.Controls.Button)sender, "Copied");
    }

    private async void PhoneLinkToMyPhone_Click(object sender, RoutedEventArgs e) =>
        await SendToMyPhoneAsync((System.Windows.Controls.Button)sender, $"Connect link for {A.Settings.PcName}", PhoneLink);

    private async void InviteToMyPhone_Click(object sender, RoutedEventArgs e) =>
        await SendToMyPhoneAsync((System.Windows.Controls.Button)sender, $"Invite link for {A.Settings.PcName} (for another PC)", RemoteLinkBox.Text);

    /// <summary>Shows a link on "my phone": right away if it's connected, else when PC Remote is next open on it.</summary>
    private async Task SendToMyPhoneAsync(System.Windows.Controls.Button button, string title, string text)
    {
        button.IsEnabled = false;
        var (live, posted) = await A.Host.SendToMyPhonesAsync(title, text);
        button.IsEnabled = true;
        if (live + posted == 0)
        {
            MessageBox.Show(this, A.Settings.KnownPhones.Any(p => p.MyPhone)
                    ? "Your phone isn't connected, and without Access from anywhere this PC can't reach it. Connect the phone, or turn on Access from anywhere."
                    : "No phone is chosen as yours yet: Home › My phone › Choose….",
                "PC Remote");
            return;
        }
        Flash(button, live > 0 ? "Sent" : "Sent: arrives soon");
        AddActivity($"Sent a link to your phone");
    }

    private static async void Flash(System.Windows.Controls.Button b, string text)
    {
        var old = b.Content;
        b.Content = text;
        await Task.Delay(2500);
        b.Content = old;
    }

    /// <summary>"Send to my phone" buttons show only once a phone is marked as mine.</summary>
    public void UpdateMyPhoneButtons()
    {
        KnownPhone? mine;
        lock (A.Settings) mine = A.Settings.KnownPhones.FirstOrDefault(p => p.MyPhone);
        // Shown only when the link can get there: the phone is connected, or (access from anywhere) it picks it up
        // from the meeting point while PC Remote is open on it (within 15 s), or when it's opened later.
        bool connected = mine != null && A.Host.Sessions.Any(s => s.PhoneId == mine.PhoneId);
        bool canSend = mine != null && (connected || A.Host.Remote.Enabled);
        PhoneLinkToMyPhoneButton.Visibility = InviteToMyPhoneButton.Visibility = canSend ? Visibility.Visible : Visibility.Collapsed;
        string tip = connected ? $"Shows the link on {mine!.Name} now, to copy or share from there"
            : $"{mine?.Name} isn't connected: it gets the link within 15 seconds if PC Remote is open on it, or when PC Remote is opened (or Check for messages)";
        PhoneLinkToMyPhoneButton.ToolTip = InviteToMyPhoneButton.ToolTip = tip;

        // Home › Trusted devices (My phone on top)
        RenderTrustedDevices();
        if (mine == null)
        {
            // "No phone chosen" and a + (on the row drawn by RenderTrustedDevices).
            MyPhoneText.Visibility = Visibility.Collapsed;
            MyPhoneButton.Visibility = Visibility.Collapsed;
            return;
        }
        // Just "Connected now" / "Last seen …" (on the row above); Change is the swap icon there.
        MyPhoneText.Visibility = Visibility.Collapsed;
        MyPhoneButton.Visibility = Visibility.Collapsed;
    }

    /// <summary>Home › My phone: pick one of the phones that connected here (only one can be "my phone").</summary>
    private void ChooseMyPhone_Click(object sender, RoutedEventArgs e)
    {
        List<KnownPhone> phones;
        lock (A.Settings) phones = A.Settings.KnownPhones.Where(p => !p.PhoneId.StartsWith("pc-")).OrderByDescending(p => p.LastSeen).Take(12).ToList();
        var menu = new System.Windows.Controls.ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        void Pick(string? id)
        {
            if (id == null) { if (phones.FirstOrDefault(p => p.MyPhone) is { } m) _ = RemoveMyPhoneAsync(m); }
            else if (Known(id) is { } k) _ = SetMyPhoneAsync(k);
        }
        foreach (var p in phones)
        {
            var pp = p;
            var item = new System.Windows.Controls.MenuItem
            {
                Header = $"{(p.Name.Length > 0 ? p.Name : "Phone")}  ({(A.Host.Sessions.Any(s => s.PhoneId == p.PhoneId) ? "connected now" : "last seen " + Ago(p.LastSeen))})",
                IsCheckable = true, IsChecked = p.MyPhone,
            };
            item.Click += (_, _) => Pick(pp.PhoneId);
            menu.Items.Add(item);
        }
        if (phones.Count == 0)
            menu.Items.Add(new System.Windows.Controls.MenuItem { Header = "No phone has connected yet: connect yours first", IsEnabled = false });
        if (phones.Any(p => p.MyPhone))
        {
            menu.Items.Add(new System.Windows.Controls.Separator());
            var none = new System.Windows.Controls.MenuItem { Header = "No phone" };
            none.Click += (_, _) => Pick(null);
            menu.Items.Add(none);
        }
        menu.IsOpen = true;
    }

    private void HideInviteLink()
    {
        RemoteLinkBox.Text = "";
        RemoteLinkRow.Visibility = RemoteLinkHint.Visibility = Visibility.Collapsed;
    }

    private void RemoteNewKey_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Cancel all invite links? Every link you sent, and every phone's Connect code, stops working over the internet. " +
                "Phones need to scan the Connect code again; PCs need a new invite link.",
                "PC Remote", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        A.Host.Remote.Configure(true, newKey: true);
        foreach (var x in A.Host.Sessions.Where(x => x.IsRemote)) x.Close();
        HideInviteLink();
        UpdateConnectQr(WebServer.GetLocalIPv4());
    }

    /// <summary>The first file from a device: ask the person at this PC (remembered for that device).</summary>
    private async Task<bool> AskFilesApproval(ClientSession s, string name, long size)
    {
        ShowFromTray();
        string kb = size >= 1 << 20 ? $"{size / (1024.0 * 1024):0.#} MB" : $"{Math.Max(1, size / 1024)} KB";
        var (ok, _) = await AskWindow.AskAsync(this, "PC Remote: receive files?", $"Receive files from \"{s.DeviceName}\"?",
            $"It wants to send you \"{name}\" ({kb}). Files are saved in Documents\\PcRemote. You won't be asked again for {s.DeviceName}.",
            "Allow", "Don't allow", stillWanted: () => A.Host.IsConnected(s));
        AddActivity(ok ? $"Allowed files from {s.DeviceName}" : $"Refused a file from {s.DeviceName}");
        return ok;
    }

    /// <summary>Another PC asks to be friends: ask the person at this PC.</summary>
    private async Task<bool> AskFriendApproval(ClientSession s, string name)
    {
        ShowFromTray();
        string who = name.Length > 0 ? name : s.DeviceName;
        var (ok, _) = await AskWindow.AskAsync(this, "PC Remote: become friends?", $"Be friends with \"{who}\"?",
            $"It asks to be friends with this PC{(s.IsRemote ? " (over the internet)" : "")}. Friends connect to each other without links " +
            "or asking, on the network or over the internet. Accept only if it's your own PC or someone you trust.",
            "Be friends", "No", stillWanted: () => A.Host.IsConnected(s));
        AddActivity(ok ? $"Friends with {who}" : $"Refused {who} as a friend");
        return ok;
    }

    /// <summary>
    /// 1.5.0: a PC that isn't a friend asks for something, one question with "Also be friends":
    /// friend (just that), control (control this PC), give (its monitors become this PC's screens), use (it wants
    /// this PC's monitors: the start panel asks which, then this PC connects to it).
    /// </summary>
    private async Task<RemoteHost.RequestAnswer> AskRequest(ClientSession s, string mode)
    {
        ShowFromTray();
        string who = s.DeviceName.Replace(" (PC)", "");
        const string friendTick = "Also be friends (connect without asking next time)";
        if (mode == "use")
        {
            var choice = Viewer.ScreensStartWindow.Ask(who, $"{who} asks to use this PC's monitors as extra screens.",
                askFriend: true, closeAfter: ApprovalWindow.Seconds);
            if (choice == null || !A.Host.IsConnected(s)) { AddActivity($"Didn't let {who} use this PC's monitors"); return new(false, false); }
            AddActivity($"Showing {who}'s screens");
            Viewer.ScreensSession.Remember(choice);
            // After the answer: connect to it (it expects this PC and lets it in without asking).
            string address = s.Address;
            return new(true, choice.BeFriends, () => Dispatcher.BeginInvoke(() => _ = StartScreensForRequestAsync(s, who, address, choice)));
        }
        var (heading, body, yes) = mode switch
        {
            "friend" => ($"Be friends with \"{who}\"?",
                "Friends connect to each other without links or asking, on the network or over the internet. Accept only if it's your own PC or someone you trust.",
                "Be friends"),
            "give" => ($"Use \"{who}\"'s monitors as extra screens?",
                $"{who} offers its monitors as extra screens for this PC. Its mouse and keyboard may work this PC too, if someone there chooses that.",
                "Accept"),
            _ => ($"Let \"{who}\" control this PC?",
                $"It's connecting {(s.IsRemote ? "over the internet" : "on this network")} and will see this PC's screen and use its mouse and keyboard. Allow it only if you know this PC.",
                "Allow"),
        };
        var (ok, friend) = await AskWindow.AskAsync(this, "PC Remote", heading, body, yes, "No",
            tick: mode == "friend" ? null : friendTick, stillWanted: () => A.Host.IsConnected(s));
        if (mode == "friend") friend = ok;
        AddActivity(!ok ? $"Didn't accept {who}" : friend ? $"Friends with {who}" : $"Allowed {who} this time");
        return new(ok, friend);
    }

    /// <summary>First internet connection of a phone: ask the person at this PC.</summary>
    /// <summary>A device that isn't ★ trusted or My phone wants to connect: this time, always (★), or no.</summary>
    private Task<Approval> AskDeviceApproval(ClientSession s)
    {
        ShowFromTray();
        string route = s.IsRemote ? $"over the internet (from {s.Address})" : s.Transport == "Bluetooth" ? "over Bluetooth" : $"on this network (from {s.Address})";
        var w = new ApprovalWindow(s.DeviceName, s.PhoneId.StartsWith("pc-"), route, s.Replaces, A.Settings.MaxPhones);
        if (IsVisible) w.Owner = this;
        var done = new TaskCompletionSource<Approval>();
        // 1.5.0: the device gave up: the question goes (an Allow then would disconnect someone for nothing).
        var gone = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        gone.Tick += (_, _) => { if (!A.Host.IsConnected(s)) { gone.Stop(); w.Cancel(); } };
        gone.Start();
        w.Closed += (_, _) => gone.Stop();
        w.Closed += (_, _) =>
        {
            AddActivity(w.Answer switch
            {
                Approval.Trust => $"Allowed {s.DeviceName} and trusted it",
                Approval.Once => $"Allowed {s.DeviceName} this time",
                _ => $"Didn't allow {s.DeviceName}",
            });
            done.TrySetResult(w.Answer);
            RenderWhoConnected();
        };
        w.Show();
        return done.Task;
    }

    private async void RestartAdmin_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--show --after {Environment.ProcessId}")
            {
                UseShellExecute = true,
                Verb = "runas",
            });
        }
        catch (System.ComponentModel.Win32Exception) { return; } // admin prompt declined
        _tray.Visible = false;
        await A.ExitAppAsync();
    }

    private static BitmapImage MakeQr(string text)
    {
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        byte[] png = new PngByteQRCode(data).GetGraphic(10, drawQuietZones: false);
        var img = new BitmapImage();
        using var ms = new MemoryStream(png);
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.StreamSource = ms;
        img.EndInit();
        img.Freeze();
        return img;
    }

    // ------------------------------------------------------------------ tray

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        RefreshStatus(); // network may have changed while hidden
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Closing the window keeps PC Remote running in the tray so phones stay connected.
        e.Cancel = true;
        Hide();
        if (!_trayHintShown)
        {
            _trayHintShown = true;
            _tray.ShowBalloonTip(3000, "PC Remote is still running", "Phones can still connect. Right-click the tray icon to exit.", WinForms.ToolTipIcon.Info);
        }
    }

    private System.Drawing.Icon? _trayIcon, _trayIconInUse;
    private bool _trayInUse;

    /// <summary>
    /// 1.5.1: a red dot on the tray icon while another PC (or a device over the internet) uses this PC, the same
    /// times the red-dot bar shows, so it's seen with the bar made small too.
    /// </summary>
    private void UpdateTrayDot()
    {
        bool inUse = A.Host.Sessions.Any(Viewer.ControlledBar.Shows);
        if (inUse == _trayInUse && _trayIcon != null) return;
        _trayIcon ??= _tray.Icon;
        if (_trayIcon == null) return;
        _trayIconInUse ??= WithRedDot(_trayIcon);
        _trayInUse = inUse;
        _tray.Icon = inUse ? _trayIconInUse : _trayIcon;
        if (inUse)
        {
            var who = A.Host.Sessions.Where(Viewer.ControlledBar.Shows).Select(s => s.DeviceName.Replace(" (PC)", ""));
            string text = "PC Remote — used by " + string.Join(", ", who);
            _tray.Text = text.Length > 63 ? text[..62] + "…" : text; // the tray's limit
        }
    }

    private static System.Drawing.Icon WithRedDot(System.Drawing.Icon icon)
    {
        using var bmp = icon.ToBitmap();
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float d = bmp.Width * 0.5f, x = bmp.Width - d, y = bmp.Height - d;
            using var ring = new System.Drawing.SolidBrush(System.Drawing.Color.White);
            g.FillEllipse(ring, x - 1, y - 1, d + 1, d + 1);
            using var red = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(0xE5, 0x39, 0x35));
            g.FillEllipse(red, x, y, d - 1, d - 1);
        }
        return System.Drawing.Icon.FromHandle(bmp.GetHicon());
    }

    /// <summary>The app icon at the tray's size (16 px, or 20/24 px on high-DPI screens).</summary>
    private static System.Drawing.Icon LoadTrayIcon()
    {
        using var s = typeof(MainWindow).Assembly.GetManifestResourceStream("PcRemote.ico");
        return s != null ? new System.Drawing.Icon(s, WinForms.SystemInformation.SmallIconSize) : System.Drawing.SystemIcons.Application;
    }

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);

    public void ShowFromOtherLaunch()
    {
        ShowFromTray();
        _ = OpenPendingLinkAsync();
    }

    /// <summary>A pcremote:// link was clicked (an invite, or a phone's Connect link with the internet key): connect.</summary>
    private async Task OpenPendingLinkAsync()
    {
        var link = LinkHandler.Take();
        if (link == null) return;
        ShowFromTray();
        ControlTab.IsChecked = true;
        BuildViewerUi();
        await ConnectByInviteAsync(link);
    }

    internal void HideTray() => _tray.Visible = false;

    private void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }
}
