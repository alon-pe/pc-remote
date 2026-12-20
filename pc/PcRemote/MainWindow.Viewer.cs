using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PcRemote.Services;
using PcRemote.Services.Remote;
using PcRemote.Viewer;

namespace PcRemote;

/// <summary>The "Control a PC" tab: my PCs (saved), PCs found on this network, an address box, an invite link
/// box; and who connected to this PC.</summary>
public partial class MainWindow
{
    private readonly StackPanel _myPcs = new();
    private readonly StackPanel _foundList = new();
    private TextBlock? _foundHeader;
    private readonly TextBox _addressBox = new() { Margin = new Thickness(0, 6, 8, 0), MinWidth = 220 };
    private Dictionary<string, FoundPc> _found = new();
    private bool _searching;

    /// <summary>A text box that fills the row with its button always visible on the right (a long invite link
    /// scrolls inside the box instead of pushing the button away), with a ✕ that clears it. Enter presses the button.</summary>
    private Grid InputRow(TextBox box, Button button)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        box.MinWidth = 0;
        box.HorizontalAlignment = HorizontalAlignment.Stretch;
        box.Padding = new Thickness(8, 6, 34, 6); // room for the ✕
        box.KeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Enter) return;
            e.Handled = true;
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        };
        var clear = new Button
        {
            Style = (Style)FindResource("IconButton"), Content = "", FontSize = 11, Padding = new Thickness(7),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 6, 12, 0), ToolTip = "Clear", Visibility = Visibility.Collapsed,
        };
        System.Windows.Automation.AutomationProperties.SetName(clear, "Clear");
        clear.Click += (_, _) => { box.Clear(); box.Focus(); };
        box.TextChanged += (_, _) => clear.Visibility = box.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumn(button, 1);
        button.VerticalAlignment = VerticalAlignment.Top;
        g.Children.Add(box);
        g.Children.Add(clear);
        g.Children.Add(button);
        return g;
    }

    private TextBlock? _viewerHint;
    private bool _viewerBuilt;

    private sealed record FoundPc(string Id, string Name, string Host, int Port, bool Password);

    public void BuildViewerUi()
    {
        if (_viewerBuilt) return;
        _viewerBuilt = true;
        var p = ViewerPanel;
        p.Children.Add(Text("See another PC's screen and use your mouse and keyboard on it, as if you were sitting there " +
                            "(Win and Alt+Tab too; Ctrl+Alt+Shift+M opens the menu). The other PC needs PC Remote 1.2 or newer, running.", top: 0));

        // ---- My PCs (saved after the first connection) + Search
        var head = new DockPanel { Margin = new Thickness(0, 16, 0, 6) };
        var search = Btn("Search again", async (_, _) => await SearchPcsAsync(), top: 0);
        search.Padding = new Thickness(12, 5, 12, 5);
        search.ToolTip = "Ask this network again which PCs are running PC Remote";
        DockPanel.SetDock(search, Dock.Right);
        head.Children.Add(search);
        head.Children.Add(new TextBlock { Text = "My PCs", FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        p.Children.Add(head);
        p.Children.Add(_myPcs);

        _foundHeader = new TextBlock { Text = "Found on this network", FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 6) };
        p.Children.Add(_foundHeader);
        p.Children.Add(_foundList);

        p.Children.Add(new TextBlock { Text = "Not in the list?", FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 18, 0, 0) });
        p.Children.Add(Text("Its address (same network, shown in PC Remote on that PC)", top: 6));
        var go = Btn("Connect", async (_, _) =>
        {
            var (host, port) = ParseAddress(_addressBox.Text);
            if (host.Length > 0) await ConnectToPcAsync(host, port);
        }, top: 6);
        p.Children.Add(InputRow(_addressBox, go));

        p.Children.Add(Text("Or an invite link (from anywhere: on the other PC, Control a PC › Create invite link)", top: 12));
        var inviteBox = new TextBox { Margin = new Thickness(0, 6, 8, 0) };
        p.Children.Add(InputRow(inviteBox, Btn("Connect", async (_, _) => await ConnectByInviteAsync(inviteBox.Text), top: 6)));

        p.Children.Add(Text("Or a code (on the other PC: Home › Code › Generate a code)", top: 12));
        var codeBox = new TextBox { Margin = new Thickness(0, 6, 8, 0), MaxLength = 7, FontFamily = new FontFamily("Consolas"), FontSize = 15 };
        System.Windows.Automation.AutomationProperties.SetName(codeBox, "Code");
        var codeGo = Btn("Connect", async (_, _) => await ConnectByCodeAsync(codeBox.Text), top: 6);
        codeBox.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) codeGo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); };
        p.Children.Add(InputRow(codeBox, codeGo));

        _viewerHint = Text("", top: 10);
        p.Children.Add(_viewerHint);
        RenderPcLists();
        _ = SearchPcsAsync();
    }

    /// <summary>
    /// One row: an icon, a name with a status line, and buttons on the right; when the row is too narrow for both
    /// (small window), the buttons move to a line of their own under the name.
    /// </summary>
    private Border DeviceRowUi(string icon, string name, string status, params Button?[] buttons)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        g.Children.Add(new TextBlock
        {
            Text = icon, FontFamily = (FontFamily)FindResource("Icons"), FontSize = 16, Foreground = B("Muted"),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0),
        });
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = B("Fg") });
        texts.Children.Add(new TextBlock { Text = status, FontSize = 12, Foreground = B("Muted"), TextWrapping = TextWrapping.Wrap });
        Grid.SetColumn(texts, 1);
        g.Children.Add(texts);
        var row = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        foreach (var b in buttons)
        {
            if (b == null) continue;
            b.Margin = new Thickness(8, 0, 0, 0);
            b.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(b);
        }
        g.Children.Add(row);
        var border = new Border { Background = B("Field"), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 9, 10, 9), Margin = new Thickness(0, 0, 0, 6), Child = g };

        void Place(bool below)
        {
            Grid.SetRow(row, below ? 1 : 0);
            Grid.SetColumn(row, below ? 1 : 2);
            row.Margin = below ? new Thickness(-8, 8, 0, 0) : new Thickness(0);
            row.HorizontalAlignment = below ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        }
        Place(false);
        border.SizeChanged += (_, _) =>
        {
            row.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            // Keep at least ~240 px for the name and its status, else buttons go under them.
            bool below = border.ActualWidth - border.Padding.Left - border.Padding.Right - 30 - row.DesiredSize.Width < 240;
            if (below != (Grid.GetRow(row) == 1)) Place(below);
        };
        return border;
    }

    private Button IconBtn(string glyph, string tip, RoutedEventHandler click)
    {
        var b = new Button { Style = (Style)FindResource("IconButton"), Content = glyph, ToolTip = tip };
        System.Windows.Automation.AutomationProperties.SetName(b, tip);
        b.Click += click;
        return b;
    }

    private static string Ago(DateTime t)
    {
        var d = DateTime.Now - t;
        return t == default ? "" : d.TotalMinutes < 1 ? "just now" : d.TotalHours < 1 ? $"{(int)d.TotalMinutes} min ago"
            : t.Date == DateTime.Today ? $"today {t:HH:mm}" : t.Date == DateTime.Today.AddDays(-1) ? $"yesterday {t:HH:mm}" : t.ToString("d MMM");
    }

    /// <summary>My PCs (saved, with how they'd be reached now) and PCs found on this network that aren't saved.</summary>
    internal void RenderPcLists()
    {
        RenderHomePcs();
        _myPcs.Children.Clear();
        List<KnownPc> saved;
        lock (A.Settings) saved = A.Settings.KnownPcs.OrderByDescending(k => k.LastUsed).ToList();
        foreach (var k in saved)
        {
            _found.TryGetValue(k.Id, out var here);
            string how = here != null ? $"On this network · {here.Host}"
                : k.RemoteKey != null ? "Over the internet (invite saved)"
                : _searching ? "Looking on this network…" : "Not found on this network";
            string used = Ago(k.LastUsed);
            var kk = k;
            var connect = Btn("Connect", async (_, _) => await ConnectToPcAsync(here?.Host ?? kk.Host, here?.Port ?? kk.Port, kk.Id),
                here != null || k.RemoteKey != null ? "Primary" : null, top: 0);
            connect.Padding = new Thickness(14, 5, 14, 5);
            Button? ask = null;
            if (k.Friend)
            {
                ask = Btn("Ask to connect", async (_, _) => await AskToConnectAsync(kk, here), top: 0);
                ask.Padding = new Thickness(12, 5, 12, 5);
                ask.ToolTip = $"Asks {k.Name} to connect to this PC (to see and control it). PC Remote must be running there.";
            }
            // "Be its screens" (1.3.8): this PC's monitors become extra screens for that PC.
            var screens = Btn("Be its screens", async (_, _) => await StartScreensAsync(kk, here), top: 0);
            screens.Padding = new Thickness(12, 5, 12, 5);
            screens.ToolTip = $"This PC's monitors become extra screens for {k.Name}: its windows and mouse can move onto them " +
                              "(you work on it with its own keyboard and mouse). Pause or stop with the tab at the top of each screen.";
            // And from the other side: ask a friend to be this PC's screens.
            Button? useScreens = null;
            if (k.Friend)
            {
                useScreens = Btn("Use its screens", async (_, _) => await AskToConnectAsync(kk, here, "screens"), top: 0);
                useScreens.Padding = new Thickness(12, 5, 12, 5);
                useScreens.ToolTip = $"Asks {k.Name} to show this PC's extra screens on its monitors. Someone there accepts once; PC Remote must be running there.";
            }
            var star = IconBtn(k.Friend ? "\uE735" : "\uE734", k.Friend ? "Friends: click to stop" : "Become friends",
                async (_, _) => { if (kk.Friend) Unfriend(kk); else await MakeFriendAsync(kk, here); });
            if (k.Friend) star.Foreground = B("Accent");
            var forget = IconBtn("\uE711", "Forget this PC", (_, _) => ForgetPc(kk));
            string status = (k.Friend ? "★ Friend · " : "") + how + (used.Length > 0 ? $" · last used {used}" : "");
            _myPcs.Children.Add(DeviceRowUi("\uE7F4", k.Nickname ?? k.Name, status, ask, useScreens, screens, connect, star, forget));
        }
        if (saved.Count == 0)
            _myPcs.Children.Add(Text("None yet. PCs you connect to are kept here, so next time it's one click.", top: 0));

        _foundList.Children.Clear();
        var others = _found.Values.Where(f => !saved.Any(k => k.Id == f.Id)).OrderBy(f => f.Name).ToList();
        foreach (var f in others)
        {
            var ff = f;
            var connect = Btn("Connect", async (_, _) => await ConnectToPcAsync(ff.Host, ff.Port, ff.Id), "Primary", top: 0);
            connect.Padding = new Thickness(14, 5, 14, 5);
            _foundList.Children.Add(DeviceRowUi("", f.Name, $"{f.Host}{(f.Port != AppSettings.DefaultPort ? $":{f.Port}" : "")}{(f.Password ? " · password" : "")}", connect));
        }
        if (others.Count == 0)
            _foundList.Children.Add(Text(_searching ? "Searching…" : "No other PC running PC Remote answered on this network.", top: 0));
    }

    /// <summary>
    /// Opens a signed-in connection to a saved PC without a viewer: on this network first (where it was just found,
    /// or its saved address), else over the internet with its saved key. Asks for its password if needed.
    /// </summary>
    private async Task<PcClient> OpenSignedInAsync(KnownPc k, FoundPc? here, (int, string)? further = null, object? request = null, bool expected = false)
    {
        string host = here?.Host ?? k.Host;
        int port = here?.Port ?? k.Port;
        async Task<PcClient> Open()
        {
            if (host.Length > 0)
            {
                try { return await PcClient.ConnectAsync(host, port, k.Fingerprint, CancellationToken.None); }
                catch when (k.RemoteKey != null) { /* not here: over the internet */ }
            }
            if (k.RemoteKey == null) throw new InvalidOperationException($"{k.Name} isn't on this network, and there's no invite saved to reach it over the internet.");
            return await PcClient.ConnectRemoteAsync(k.RemoteKey, k.Fingerprint, CancellationToken.None);
        }
        var pc = await Open();
        pc.MayBeExpected = expected;
        string? key = k.PasswordKey;
        while (true)
        {
            var err = await pc.LoginAsync(key, pc.Link == "Internet" ? k.RemoteKey : null, further, request);
            if (err == null) break;
            await pc.DisposeAsync();
            if (err != "password") throw new InvalidOperationException(err);
            string? pw = AskPassword(k.Name, wrong: key != null);
            if (pw == null) throw new OperationCanceledException();
            key = PcClient.PasswordKey(k.Id, pw);
            pc = await Open();
            pc.MayBeExpected = expected;
        }
        if (key != k.PasswordKey) lock (A.Settings) { k.PasswordKey = key; A.Settings.Save(); }
        return pc;
    }

    /// <summary>Sends one message and waits for the reply of the same type.</summary>
    private static async Task<JsonElement> RequestAsync(PcClient pc, object message, string replyType, TimeSpan timeout)
    {
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        void On(JsonElement m) { if (PcClient.Str(m, "t") == replyType) reply.TrySetResult(m); }
        pc.Message += On;
        try
        {
            await pc.SendAsync(message);
            return await reply.Task.WaitAsync(timeout);
        }
        finally { pc.Message -= On; }
    }

    /// <summary>★: asks the other PC to be friends (the person there accepts); both PCs then keep each other's card.</summary>
    private async Task MakeFriendAsync(KnownPc k, FoundPc? here)
    {
        if (MessageBox.Show(this, $"Become friends with {k.Name}?\n\nBoth PCs keep each other in My PCs and can connect to each other " +
                "on the network or over the internet without links or asking. Someone at " + k.Name + " has to accept.",
                "PC Remote", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        Hint($"Asking {k.Name} to be friends… (someone there has to accept)");
        try
        {
            await using var pc = await OpenSignedInAsync(k, here);
            if (pc.Fingerprint.Length > 0 && k.Fingerprint.Length > 0 && !string.Equals(pc.Fingerprint, k.Fingerprint, StringComparison.OrdinalIgnoreCase))
                throw new CryptographicException($"This isn't the {k.Name} you connected to before: its security key changed.");
            var card = Friends.MyCard(A.Settings, A.Host.Remote.Enabled);
            card["t"] = "friend";
            var r = await RequestAsync(pc, card, "friend", TimeSpan.FromSeconds(100));
            if (!(r.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True))
            {
                Hint(PcClient.Str(r, "reason") is { Length: > 0 } why ? why : $"{k.Name} didn't accept.");
                return;
            }
            if (Friends.IdOf(r) != k.Id) throw new InvalidOperationException("The other PC answered with another PC's card.");
            Friends.Save(A.Settings, r, here?.Host);
            AddActivity($"Friends with {k.Name}");
            Hint($"You and {k.Name} are friends now." +
                (A.Host.Remote.Enabled ? "" : " Turn on Access from anywhere (on the right) so it can reach this PC from other networks too."));
        }
        catch (OperationCanceledException) { Hint(""); }
        catch (Exception ex)
        {
            Hint(ex is TimeoutException ? $"{k.Name} didn't answer." : ex.Message);
            Log.Write($"Friends: asking {k.Name} failed: {ex.Message}");
        }
        RenderPcLists();
        RenderWhoConnected();
    }

    private void Unfriend(KnownPc k)
    {
        if (MessageBox.Show(this, $"Stop being friends with {k.Name}? It stays in My PCs, but it will have to be allowed again before " +
                "connecting to this PC over the internet.", "PC Remote", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        Friends.Remove(A.Settings, k.Id);
        AddActivity($"No longer friends with {k.Name}");
        RenderPcLists();
        RenderWhoConnected();
    }

    /// <summary>Asks a friend to connect to this PC (it shows "… asks you to connect").</summary>
    private async Task AskToConnectAsync(KnownPc k, FoundPc? here, string mode = "")
    {
        Hint($"Asking {k.Name}…");
        try
        {
            await using var pc = await OpenSignedInAsync(k, here);
            var r = await RequestAsync(pc, new { t = "ask", mode }, "ask", TimeSpan.FromSeconds(10));
            bool ok = r.TryGetProperty("ok", out var v) && v.ValueKind == JsonValueKind.True;
            if (ok && r.TryGetProperty("already", out var al) && al.ValueKind == JsonValueKind.True)
            {
                Hint($"Already asked: {k.Name} still shows your earlier request.");
                return;
            }
            Hint(ok
                ? mode == "screens" ? $"Asked. When someone at {k.Name} accepts, its monitors become extra screens for this PC."
                    : $"Asked. {k.Name} shows your request; when someone there accepts, it connects to this PC."
                : $"{k.Name} doesn't have this PC as a friend any more.");
            if (ok) AddActivity($"Asked {k.Name} to connect");
        }
        catch (OperationCanceledException) { Hint(""); }
        catch (Exception ex)
        {
            Hint(ex is TimeoutException ? $"{k.Name} didn't answer." : ex.Message);
            Log.Write($"Friends: asking {k.Name} to connect failed: {ex.Message}");
        }
    }

    /// <summary>1.5.1: friends whose "asks you to connect" question is open (one at a time each).</summary>
    private readonly HashSet<string> _askOpenFrom = [];

    /// <summary>On this PC: a friend asked us to connect to it.</summary>
    public void OnAskedToConnect(string id, string name, string mode = "")
    {
        KnownPc? k;
        lock (A.Settings) k = A.Settings.KnownPcs.FirstOrDefault(x => x.Id == id && x.Friend);
        if (k == null) return;
        ShowFromTray();
        AddActivity($"{k.Name} asked you to connect");
        if (mode == "screens")
        {
            // The start panel asks (which monitors, mouse and keyboard); Cancel = no.
            _found.TryGetValue(k.Id, out var near);
            _askOpenFrom.Add(k.Id);
            _ = StartScreensAsync(k, near, $"{k.Name} asks to use this PC's monitors as extra screens.", onAsked: () => _askOpenFrom.Remove(k.Id));
            return;
        }
        _askOpenFrom.Add(k.Id);
        bool yes;
        try
        {
            yes = MessageBox.Show(this, $"{k.Name} asks you to connect to it (to see and control it).\n\nConnect now?",
                "PC Remote", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
        }
        finally { _askOpenFrom.Remove(k.Id); }
        if (!yes) return;
        ControlTab.IsChecked = true;
        _found.TryGetValue(k.Id, out var here);
        _ = ConnectToPcAsync(here?.Host ?? k.Host, here?.Port ?? k.Port, k.Id);
    }


    /// <summary>"Be its screens": this PC's monitors show [k]'s extra screens (Viewer/ScreensSession.cs).</summary>
    private async Task StartScreensAsync(KnownPc k, FoundPc? here, string? intro = null, object? request = null, Action? onAsked = null)
    {
        ScreensChoice? choice;
        try { choice = ScreensStartWindow.Ask(k.Name, intro); }
        finally { onAsked?.Invoke(); }
        if (choice == null) return;
        ScreensSession.Remember(choice);
        Hint($"Connecting to {k.Name}…");
        try
        {
            if (request != null) Hint($"Asking {k.Name}… (someone there has to accept)");
            var pc = await OpenSignedInAsync(k, here, request: request);
            if (pc.PcId == A.Settings.DeviceId)
            {
                await pc.DisposeAsync();
                Hint("That's this PC.");
                return;
            }
            Hint("");
            AfterSignedIn(pc, here?.Host);
            AddActivity($"Showing {pc.PcName}'s screens");
            await ScreensSession.StartAsync(pc, (n, secret) => OpenSignedInAsync(k, here, (n, secret)), choice);
        }
        catch (OperationCanceledException) { Hint(""); }
        catch (Exception ex)
        {
            Hint(ex is TimeoutException ? $"{k.Name} didn't answer." : ex.Message);
            Log.Write($"Screens: showing {k.Name} failed: {ex.Message}");
        }
    }

    private void ForgetPc(KnownPc k)
    {
        if (MessageBox.Show(this, $"Forget {k.Name}? Its saved address, password and invite are removed from this PC. " +
                "To connect again you'll need its address or a new invite link.", "PC Remote",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        lock (A.Settings)
        {
            A.Settings.KnownPcs.RemoveAll(x => x.Id == k.Id);
            A.Settings.Save();
        }
        AddActivity($"Forgot {k.Name}");
        RenderPcLists();
    }

    /// <summary>"Who connected to this PC": phones and PCs seen here, newest first.</summary>
    public void RenderWhoConnected()
    {
        var p = WhoConnectedPanel;
        p.Children.Clear();
        List<KnownPhone> list;
        lock (A.Settings) list = A.Settings.KnownPhones.OrderByDescending(x => x.LastSeen).Take(12).ToList();
        var now = A.Host.Sessions.Select(s => s.PhoneId).ToHashSet();
        foreach (var d in list)
        {
            bool pc = d.PhoneId.StartsWith("pc-");
            var bits = new List<string>();
            bits.Add(now.Contains(d.PhoneId) ? "Connected now" : $"Last {Ago(d.LastSeen)}");
            if (d.LastLink.Length > 0) bits.Add(d.LastLink == "Wi-Fi" ? "network" : d.LastLink.ToLowerInvariant());
            if (d.TrustedKey != null) bits.Add("can unlock");
            if (d.RemoteAllowed) bits.Insert(0, "Trusted");
            if (d.MyPhone) bits.Insert(0, "My phone");
            var dd = d;
            var remove = IconBtn("\uE711", "Remove", (_, _) => RemoveDevice(dd));
            Button? invite = null;
            if (!pc && A.Host.Remote.Enabled && !now.Contains(d.PhoneId))
            {
                invite = Btn("Invite", async (s, _) =>
                {
                    var b = (Button)s;
                    b.IsEnabled = false;
                    bool ok = await A.Host.Remote.InviteAsync(dd.PhoneId);
                    b.Content = ok ? "Sent" : "Failed";
                    if (ok) AddActivity($"Invited {dd.Name}");
                }, top: 0);
                invite.Padding = new Thickness(12, 5, 12, 5);
                invite.ToolTip = "Shows an invite on that phone while PC Remote is open on it";
            }
            // The shield = trusted (or My phone): connects without asking on any route. Others are asked every time.
            var trust = TrustButton(dd);
            string icon = pc ? "\uE7F4" : "\uE8EA"; // PC / phone
            p.Children.Add(DeviceRowUi(icon, d.Name.Length > 0 ? d.Name : "Unknown device", string.Join(" · ", bits), invite, trust, remove));
        }
        if (list.Count == 0) p.Children.Add(Text("Nobody yet.", top: 0));
        UpdateMyPhoneButtons();
    }

    private async void RemoveDevice(KnownPhone d)
    {
        string msg = $"Remove {d.Name}? It's disconnected now if connected, and loses trusted, My phone, files allowed" +
                     (d.TrustedKey != null ? " and fingerprint unlock" : "") + ". Next time it tries to connect, you'll be asked on this PC.";
        if (MessageBox.Show(this, msg, "PC Remote", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (d.TrustedKey != null || d.PreApproved)
        {
            var err = await A.Host.Unlock.SetTrustedAsync(d, false);
            if (err != null) MessageBox.Show(this, $"{d.Name} may still be able to unlock this PC: {err}\n\nCheck Settings › Unlock with phone.", "PC Remote");
        }
        lock (A.Settings)
        {
            A.Settings.KnownPhones.RemoveAll(k => k.PhoneId == d.PhoneId);
            A.Settings.Save();
        }
        A.Host.ForgetRecent(d.PhoneId);
        foreach (var s in A.Host.Sessions.Where(s => s.PhoneId == d.PhoneId)) s.Close();
        AddActivity($"Removed {d.Name}");
        RenderWhoConnected();
        RefreshUnlockUi();
    }

    private static (string Host, int Port) ParseAddress(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return ("", 0);
        if (IPEndPoint.TryParse(text, out var ep) && ep.Port != 0) return (ep.Address.ToString(), ep.Port);
        int colon = text.LastIndexOf(':');
        if (colon > 0 && text.IndexOf(':') == colon && int.TryParse(text[(colon + 1)..], out int port)) return (text[..colon], port);
        return (text, AppSettings.DefaultPort);
    }

    /// <summary>Asks the local network who runs PC Remote (the same broadcast phones use).</summary>
    private async Task SearchPcsAsync()
    {
        if (_searching) return;
        _searching = true;
        RenderPcLists();
        var found = new Dictionary<string, FoundPc>();
        try
        {
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)) { EnableBroadcast = true };
            var req = Encoding.UTF8.GetBytes("PCREMOTE_DISCOVER");
            foreach (var target in BroadcastAddresses())
                try { await udp.SendAsync(req, req.Length, new IPEndPoint(target, 47801)); } catch { }
            using var cts = new CancellationTokenSource(1500);
            while (!cts.IsCancellationRequested)
            {
                UdpReceiveResult r;
                try { r = await udp.ReceiveAsync(cts.Token); } catch { break; }
                try
                {
                    var j = JsonDocument.Parse(r.Buffer).RootElement;
                    string id = PcClient.Str(j, "id");
                    if (PcClient.Str(j, "t") != "pc" || id.Length == 0 || id == A.Settings.DeviceId) continue; // not this PC
                    var from = r.RemoteEndPoint.Address.MapToIPv4();
                    if (IPAddress.IsLoopback(from) || WebServer.GetLocalIPv4().Contains(from.ToString())) continue; // another copy on this PC
                    int port = j.TryGetProperty("port", out var pp) && pp.TryGetInt32(out var pv) ? pv : AppSettings.DefaultPort;
                    bool pw = j.TryGetProperty("pw", out var pwv) && pwv.ValueKind == JsonValueKind.True;
                    found[id] = new FoundPc(id, PcClient.Str(j, "name"), r.RemoteEndPoint.Address.MapToIPv4().ToString(), port, pw);
                }
                catch { }
            }
        }
        catch (Exception ex) { Log.Write($"Viewer: search failed: {ex.Message}"); }
        _found = found;
        _searching = false;
        RenderPcLists();
    }

    private static IEnumerable<IPAddress> BroadcastAddresses()
    {
        yield return IPAddress.Broadcast;
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up))
            foreach (var u in ni.GetIPProperties().UnicastAddresses.Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork && u.IPv4Mask != null))
            {
                var ip = u.Address.GetAddressBytes();
                var mask = u.IPv4Mask.GetAddressBytes();
                yield return new IPAddress(ip.Select((b, i) => (byte)(b | ~mask[i])).ToArray());
            }
    }

    /// <summary>
    /// A 6-digit code from the other PC (Home › Code): it answers with its Connect link (addresses on its network, and
    /// its internet key when it allows access from anywhere). Connects on the same network when it can, else over the
    /// internet; the person there is asked to allow this PC.
    /// </summary>
    private async Task ConnectByCodeAsync(string typed)
    {
        if (ConnectCode.Clean(typed) is not { } code)
        {
            Hint("Type the 6 digits shown on the other PC.");
            return;
        }
        Hint("Looking for the PC with that code…");
        string link;
        try { link = await ConnectCode.JoinAsync(code, A.Settings.PcName, CancellationToken.None); }
        catch (Exception ex)
        {
            Hint(ex.Message);
            return;
        }
        var q = Uri.TryCreate(link, UriKind.Absolute, out var uri) ? System.Web.HttpUtility.ParseQueryString(uri.Query) : null;
        string id = q?["id"] ?? "", rk = q?["rk"] ?? "", fp = q?["fp"] ?? "";
        if (id.Length == 0) { Hint("The other PC sent something unexpected."); return; }
        if (id == A.Settings.DeviceId) { Hint("That's this PC's own code."); return; }
        int port = int.TryParse(q?["p"], out var pv) ? pv : AppSettings.DefaultPort;
        var hosts = (q?["h"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
        lock (A.Settings)
        {
            var k = A.Settings.RememberPc(id, fp);
            if (k.Name.Length == 0) k.Name = q?["n"] ?? "PC";
            if (rk.Length >= 40) k.RemoteKey = rk;
            if (k.Fingerprint.Length == 0) k.Fingerprint = fp;
            A.Settings.Save();
        }
        // The first of its addresses that answers here (same network); none: over the internet.
        string? host = null;
        foreach (var h in hosts)
        {
            using var tcp = new TcpClient();
            try { await tcp.ConnectAsync(h, port).WaitAsync(TimeSpan.FromMilliseconds(1200)); host = h; break; }
            catch { }
        }
        if (host == null && rk.Length < 40)
        {
            Hint($"{q?["n"]} isn't on this network, and it doesn't allow access from anywhere. Connect both PCs to the same network, or turn on Access from anywhere there.");
            return;
        }
        await ConnectToPcAsync(host ?? "", host == null ? 0 : port, id);
    }

    /// <summary>An invite link (pcremote://join?n=…&amp;id=…&amp;fp=…&amp;rk=…): connect over the internet.</summary>
    private async Task ConnectByInviteAsync(string text)
    {
        var link = LinkHandler.Normalize(text);
        var uri = link != null && Uri.TryCreate(link, UriKind.Absolute, out var u) ? u : null;
        // join = an invite; connect = a phone's Connect link, usable when it carries the internet key (rk).
        var q = uri != null && uri.Scheme == "pcremote" && uri.Host is "join" or "connect" ? System.Web.HttpUtility.ParseQueryString(uri.Query) : null;
        string id = q?["id"] ?? "", rk = q?["rk"] ?? "", fp = q?["fp"] ?? "";
        if (id.Length == 0 || rk.Length < 40)
        {
            Hint(uri?.Host == "connect"
                ? "That link only works on the same network (its PC doesn't allow access from anywhere). Use its address, or ask for an invite link."
                : "That isn't a PC Remote invite link.");
            return;
        }
        if (id == A.Settings.DeviceId) { Hint("That's this PC's own invite link."); return; }
        lock (A.Settings)
        {
            var k = A.Settings.RememberPc(id, fp);
            if (k.Name.Length == 0) k.Name = q?["n"] ?? "PC";
            k.RemoteKey = rk;
            if (k.Fingerprint.Length == 0) k.Fingerprint = fp;
            A.Settings.Save();
        }
        await ConnectToPcAsync("", 0, id);
    }

    /// <summary>
    /// Connects to another PC: on this network by address, or (a saved PC with an invite link) over the internet
    /// when it isn't reachable here. Signs in (asking for its password if needed) and opens the viewer.
    /// </summary>
    private async Task ConnectToPcAsync(string host, int port, string? id = null, object? request = null)
    {
        var saved = A.Settings.KnownPcs.FirstOrDefault(k => (id != null && k.Id == id) || (host.Length > 0 && k.Host == host && k.Port == port));
        string? rk = saved?.RemoteKey;
        Hint($"Connecting to {(host.Length > 0 ? host : saved?.Name)}…");
        PcClient? pc = null;
        async Task<PcClient> Open()
        {
            if (host.Length > 0)
            {
                try { return await PcClient.ConnectAsync(host, port, saved?.Fingerprint, CancellationToken.None); }
                catch when (rk != null) { /* not here: over the internet */ }
            }
            if (rk == null) throw new InvalidOperationException("No address to connect to.");
            Hint($"Connecting to {saved?.Name} over the internet…");
            return await PcClient.ConnectRemoteAsync(rk, saved?.Fingerprint, CancellationToken.None);
        }
        try
        {
            pc = await Open();
            if (pc.PcId == A.Settings.DeviceId)
            {
                await pc.DisposeAsync();
                Hint("That's this PC.");
                return;
            }
            // The same PC may have been saved under another address: use its pinned key and password.
            saved ??= A.Settings.KnownPcs.FirstOrDefault(k => k.Id == pc.PcId);
            if (saved != null && saved.Fingerprint.Length > 0 && !string.Equals(saved.Fingerprint, pc.Fingerprint, StringComparison.OrdinalIgnoreCase))
                throw new CryptographicException($"This isn't the {saved.Name} you connected to before: its security key changed.");

            string? key = saved?.PasswordKey;
            if (pc.Link == "Internet" && _viewerHint != null) _viewerHint.Text = $"Waiting for someone at {pc.PcName} to allow this PC…";
            if (request != null) Hint($"Asking {pc.PcName}… (someone there has to accept)");
            while (true)
            {
                var err = await pc.LoginAsync(key, pc.Link == "Internet" ? rk : null, request: request);
                if (err == null) break;
                if (err != "password") throw new InvalidOperationException(err);
                string? pw = AskPassword(pc.PcName, wrong: key != null);
                if (pw == null) { await pc.DisposeAsync(); Hint(""); return; }
                key = PcClient.PasswordKey(pc.PcId, pw);
                // A wrong password ends the connection after a few tries; reconnect for each attempt.
                await pc.DisposeAsync();
                pc = await Open();
            }

            lock (A.Settings)
            {
                // Updated in place: its friend mark and files permission stay (1.4.0; they used to be lost here).
                var k = A.Settings.RememberPc(pc.PcId, pc.Fingerprint);
                k.Name = pc.PcName;
                if (host.Length > 0) { k.Host = host; k.Port = port > 0 ? port : AppSettings.DefaultPort; }
                k.PasswordKey = pc.NeedsPassword ? key : null;
                if (rk != null) k.RemoteKey = rk;
                k.LastUsed = DateTime.Now;
                A.Settings.Save();
            }
            Hint("");
            AfterSignedIn(pc, host.Length > 0 ? host : null);
            RenderPcLists();
            AddActivity($"Controlling {pc.PcName} ({(pc.Link == "Internet" ? "internet" : "network")})");
            new ViewerWindow(pc).Show();
        }
        catch (Exception ex)
        {
            if (pc != null) await pc.DisposeAsync();
            string msg = ex is CryptographicException ? ex.Message
                : ex is System.Net.WebSockets.WebSocketException || ex is SocketException || ex is TimeoutException || ex is OperationCanceledException
                    ? $"Couldn't reach {host}. Is PC Remote running there, and is it on the same network?"
                    : ex.Message;
            Hint(msg);
            Log.Write($"Viewer: connecting to {host}:{port} failed: {ex.Message}");
        }
    }

    private string? AskPassword(string pcName, bool wrong)
    {
        var box = new PasswordBox { Margin = new Thickness(0, 8, 0, 0) };
        var ok = new Button { Content = "Connect", Style = (Style)FindResource("Primary"), IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var body = new StackPanel { Margin = new Thickness(20) };
        body.Children.Add(Text($"Password for {pcName}", "Fg", bold: true));
        if (wrong) body.Children.Add(Text("Wrong password, try again.", "Danger", 4));
        body.Children.Add(box);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        body.Children.Add(buttons);
        var dlg = new Window
        {
            Title = "PC Remote", Owner = this, Width = 360, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = B("Card"), Content = body, Icon = Icon,
        };
        ok.Click += (_, _) => dlg.DialogResult = true;
        dlg.Loaded += (_, _) => box.Focus();
        return dlg.ShowDialog() == true && box.Password.Length > 0 ? box.Password : null;
    }
}
