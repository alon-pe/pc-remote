using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PcRemote.Services;
using PcRemote.Viewer;

namespace PcRemote;

/// <summary>
/// 1.5.0 Home › PCs: the PCs connected now (either way), found on this network, and friends, in one list.
/// Every row has the same icon buttons in the same order: use its screens · be its screens · control it | send files ·
/// ★ friend. While its screens are in use, the first three are ⚙ screens · ⏸ pause · ■ stop. Right-click: the same
/// in words, Rename, Forget. A PC that isn't a friend gets one question there ("Also be friends" ticked).
/// </summary>
public partial class MainWindow
{
    private sealed record HomePc(string Id, string Name, KnownPc? Saved, FoundPc? Here, bool Friend,
        ClientSession? Into, ViewerWindow? Viewer, bool BeingScreens)
    {
        /// <summary>It shows this PC's screens: its monitors are this PC's extra screens.</summary>
        public bool UsesItsScreens => Into?.ScreensMode == true;
        public bool InUse => BeingScreens || UsesItsScreens;
        public bool Reachable => Here != null || Saved != null && (Saved.RemoteKey != null || Saved.Host.Length > 0);
    }

    private string? _homeSig;
    private bool _homeSearched;
    private System.Windows.Threading.DispatcherTimer? _homeTimer;

    private void Hint(string text)
    {
        if (_viewerHint != null) _viewerHint.Text = text;
        if (HomePcHint == null) return;
        HomePcHint.Text = text;
        HomePcHint.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PcFilter_Changed(object sender, RoutedEventArgs e)
    {
        _homeSig = null;
        RenderHomePcs();
    }

    private async void HomeSearch_Click(object sender, RoutedEventArgs e) => await SearchPcsAsync();

    private List<HomePc> HomePcs()
    {
        List<KnownPc> saved;
        lock (A.Settings) saved = A.Settings.KnownPcs.ToList();
        var into = A.Host.Sessions.Where(s => s.CompanionOf == null && s.PhoneId.StartsWith("pc-"))
            .GroupBy(s => Services.RemoteHost.PcIdOf(s.PhoneId)).ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.ScreensMode).First());
        var viewers = Application.Current.Windows.OfType<ViewerWindow>().Where(w => w.IsVisible).GroupBy(w => w.PcId).ToDictionary(g => g.Key, g => g.First());
        string? screensOf = ScreensSession.Current?.PcId;

        var ids = new List<string>();
        void Add(string id) { if (id.Length > 0 && id != A.Settings.DeviceId && !ids.Contains(id)) ids.Add(id); }
        foreach (var id in into.Keys) Add(id);
        foreach (var id in viewers.Keys) Add(id);
        if (screensOf != null) Add(screensOf);
        foreach (var f in _found.Values.OrderBy(f => f.Name)) Add(f.Id);
        foreach (var k in saved.Where(k => k.Friend).OrderByDescending(k => k.LastUsed)) Add(k.Id);

        return ids.Select(id =>
        {
            var k = saved.FirstOrDefault(x => x.Id == id);
            _found.TryGetValue(id, out var here);
            into.TryGetValue(id, out var s);
            viewers.TryGetValue(id, out var v);
            string name = k?.Nickname ?? (k?.Name is { Length: > 0 } n ? n : here?.Name ?? s?.DeviceName.Replace(" (PC)", "") ?? "PC");
            return new HomePc(id, name, k, here, k?.Friend == true, s, v, screensOf == id);
        }).ToList();
    }

    private string HomeStatus(HomePc p)
    {
        var bits = new List<string>();
        if (p.Friend) bits.Add("★ Friend");
        if (p.BeingScreens) bits.Add(ScreensSession.Current?.Paused == true ? "This PC is its screens (paused)" : "This PC's monitors are its screens");
        if (p.UsesItsScreens) bits.Add(p.Into!.ScreensPaused ? "Its monitors are this PC's screens (paused)" : "Its monitors are this PC's screens");
        else if (p.Into != null) bits.Add("Controlling this PC");
        if (p.Viewer != null) bits.Add("You're controlling it");
        if (p.Here != null) bits.Add($"On this network · {p.Here.Host}");
        else if (p.Into == null && p.Viewer == null && !p.BeingScreens)
            bits.Add(p.Saved?.RemoteKey != null ? "Over the internet" : _searching ? "Looking on this network…" : "Not found on this network");
        return string.Join(" · ", bits);
    }

    /// <summary>Draws Home › PCs (only when something in it changed, so tooltips and menus stay open).</summary>
    internal void RenderHomePcs()
    {
        if (HomePcList == null) return;
        if (_homeTimer == null)
        {
            // Viewers and "be its screens" start and stop without an event here: look every 2 s.
            _homeTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _homeTimer.Tick += (_, _) => RenderHomePcs();
            _homeTimer.Start();
        }
        if (!_homeSearched)
        {
            _homeSearched = true;
            _ = SearchPcsAsync();
            return; // it draws when it starts and when it's done
        }

        var all = HomePcs();
        var shown = PcFilterFriends.IsChecked == true ? all.Where(p => p.Friend).ToList()
            : PcFilterHere.IsChecked == true ? all.Where(p => p.Here != null || p.Into is { IsRemote: false }).ToList()
            : all;
        string sig = string.Join("|", shown.Select(p => $"{p.Id}:{p.Name}:{HomeStatus(p)}:{p.Into?.CanReceiveFiles}:{p.InUse}:{p.Reachable}"))
                     + $"#{_searching}#{PcFilterAll.IsChecked}{PcFilterFriends.IsChecked}";
        if (sig == _homeSig) return;
        _homeSig = sig;

        HomePcList.Children.Clear();
        foreach (var p in shown) HomePcList.Children.Add(HomeRow(p));
        if (shown.Count == 0)
        {
            var empty = Text(
                _searching ? "Searching this network…"
                : PcFilterFriends.IsChecked == true ? "No friends yet. ★ a PC to ask it to be friends: friends connect without asking, from anywhere."
                : PcFilterHere.IsChecked == true ? "No other PC running PC Remote answered on this network."
                : "", top: 2);
            if (empty.Text.Length == 0)
            {
                // The search button's own icon (the ↻ character draws the other way round).
                empty.Inlines.Add(new System.Windows.Documents.Run("No PCs yet. Open PC Remote on another PC on this network and search ( "));
                empty.Inlines.Add(new System.Windows.Documents.Run("\uE72C") { FontFamily = (System.Windows.Media.FontFamily)FindResource("Icons"), FontSize = 11, BaselineAlignment = BaselineAlignment.Baseline });
                empty.Inlines.Add(new System.Windows.Documents.Run(" ), or connect with a code or link in Control a PC."));
            }
            HomePcList.Children.Add(empty);
        }
        HomePcKey.Text = shown.Count == 0 ? "" : (_searching ? "Searching this network… · " : "") +
                         "Hover over a button to see what it does · right-click a PC for more";
    }

    private Border HomeRow(HomePc p)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(new TextBlock
        {
            Text = "", FontFamily = (FontFamily)FindResource("Icons"), FontSize = 16,
            Foreground = p.Into != null || p.Viewer != null || p.BeingScreens ? B("Accent") : B("Muted"),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0),
        });
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock { Text = p.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = B("Fg") });
        texts.Children.Add(new TextBlock { Text = HomeStatus(p), FontSize = 12, Foreground = B("Muted"), TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(texts, 1);
        g.Children.Add(texts);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        foreach (var b in HomeButtons(p)) buttons.Children.Add(b);
        Grid.SetColumn(buttons, 2);
        g.Children.Add(buttons);

        var row = new Border { Background = B("Field"), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 7, 8, 7), Margin = new Thickness(0, 0, 0, 6), Child = g };
        row.ContextMenu = HomeMenu(p);
        return row;
    }

    private Button HomeIcon(string glyph, string tip, Action click, bool enabled = true)
    {
        var b = IconBtn(glyph, tip, (_, _) => click());
        b.IsEnabled = enabled;
        b.Margin = new Thickness(2, 0, 0, 0);
        ToolTipService.SetShowOnDisabled(b, true);
        return b;
    }

    private IEnumerable<FrameworkElement> HomeButtons(HomePc p)
    {
        string n = p.Name;
        if (p.BeingScreens && ScreensSession.Current is { } cur)
        {
            yield return HomeIcon("", $"Screens: which of this PC's monitors show {n}'s screens, and its mouse and keyboard", cur.Choose);
            yield return cur.Paused
                ? HomeIcon("", "Resume: show its screens again", cur.Resume)
                : HomeIcon("", "Pause: this PC's monitors go back to this PC for now", cur.Pause);
            yield return HomeIcon("", $"Stop showing {n}'s screens", () => { cur.Stop(); RenderHomePcs(); });
        }
        else if (p.UsesItsScreens && p.Into is { } s)
        {
            Button? gear = null;
            gear = HomeIcon("", $"Screens: which of {n}'s monitors to use, its mouse and keyboard", () => ControlledBar.ShowScreensMenu(gear!, [s]));
            yield return gear;
            yield return s.ScreensPaused
                ? HomeIcon("", $"Resume: use {n}'s monitors again", () => _ = s.SendJsonAsync(new { t = "xsctl", pause = false }))
                : HomeIcon("", $"Pause: {n}'s monitors go back to it for now", () => _ = s.SendJsonAsync(new { t = "xsctl", pause = true }));
            yield return HomeIcon("", $"Stop: {n}'s monitors and mouse go back to it", () => s.Close());
        }
        else
        {
            bool can = p.Reachable;
            string notHere = $"{n} isn't on this network now";
            yield return HomeIcon("", can
                    ? $"Use its screens: asks {n} to show this PC's screens on its monitors" + (p.Friend ? "" : " (someone there accepts)")
                    : notHere,
                () => _ = HomeUseItsScreensAsync(p), can);
            yield return HomeIcon("", can
                    ? $"Be its screens: this PC's monitors become extra screens for {n}" + (p.Friend ? "" : " (someone there accepts)")
                    : notHere,
                () => _ = HomeBeItsScreensAsync(p), can);
            yield return HomeIcon("", p.Viewer != null ? $"Control it: show {n}'s window" : can
                    ? $"Control it: see {n}'s screen and use your mouse and keyboard on it" + (p.Friend ? "" : " (someone there accepts)")
                    : notHere,
                () => HomeControl(p), can || p.Viewer != null);
        }

        yield return new Border { Width = 1, Height = 18, Background = B("Muted"), Opacity = 0.35, Margin = new Thickness(8, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };

        bool files = p.Into?.CanReceiveFiles == true || p.Viewer != null || p.Reachable;
        yield return HomeIcon("", files ? $"Send files to {n}" : $"{n} isn't on this network now", () => _ = HomeSendFilesAsync(p), files);
        var star = HomeIcon(p.Friend ? "" : "",
            p.Friend ? $"Friends with {n}: click to stop being friends" : p.Reachable ? $"Ask {n} to be friends (connect without asking, from anywhere)" : $"{n} isn't on this network now",
            () => { if (p.Friend && p.Saved != null) Unfriend(p.Saved); else _ = HomeRequestAsync(p, "friend"); },
            p.Friend || p.Reachable);
        if (p.Friend) star.Foreground = B("Accent");
        yield return star;
    }

    private ContextMenu HomeMenu(HomePc p)
    {
        var m = new ContextMenu();
        void Item(string header, Action click, bool enabled = true)
        {
            var i = new MenuItem { Header = header, IsEnabled = enabled };
            i.Click += (_, _) => click();
            m.Items.Add(i);
        }
        if (p.BeingScreens && ScreensSession.Current is { } cur)
        {
            Item("Choose screens…", cur.Choose);
            Item(cur.Paused ? "Resume" : "Pause", () => { if (cur.Paused) cur.Resume(); else cur.Pause(); });
            Item($"Stop showing its screens", cur.Stop);
        }
        else if (p.UsesItsScreens && p.Into is { } s)
        {
            Item(s.ScreensPaused ? "Resume its screens" : "Pause its screens", () => _ = s.SendJsonAsync(new { t = "xsctl", pause = !s.ScreensPaused }));
            Item("Stop using its screens", s.Close);
        }
        else
        {
            Item("Use its screens", () => _ = HomeUseItsScreensAsync(p), p.Reachable);
            Item("Be its screens", () => _ = HomeBeItsScreensAsync(p), p.Reachable);
            Item(p.Viewer != null ? "Show its window" : "Control it", () => HomeControl(p), p.Reachable || p.Viewer != null);
        }
        if (p.Into != null && !p.UsesItsScreens) Item("Disconnect it (it's controlling this PC)", p.Into.Close);
        if (p.Viewer != null) Item("Stop controlling it", p.Viewer.Close);
        m.Items.Add(new Separator());
        Item("Send files…", () => _ = HomeSendFilesAsync(p), p.Into?.CanReceiveFiles == true || p.Viewer != null || p.Reachable);
        if (p.Friend && p.Saved != null) Item("Stop being friends", () => Unfriend(p.Saved));
        else Item("Ask to be friends", () => _ = HomeRequestAsync(p, "friend"), p.Reachable);
        m.Items.Add(new Separator());
        Item("Rename…", () => HomeRename(p));
        Item(p.Saved != null ? "Forget" : "Clear from the list", () => HomeForget(p));
        return m;
    }

    /// <summary>The saved PC, or for one only found now an unsaved stand-in (saved once it connects).</summary>
    private static KnownPc PcFor(HomePc p) => p.Saved ?? new KnownPc
    {
        Id = p.Id, Name = p.Here?.Name ?? p.Name, Host = p.Here?.Host ?? "", Port = p.Here?.Port ?? AppSettings.DefaultPort,
    };

    private object Request(string mode) => new { mode, card = Friends.MyCard(A.Settings, A.Host.Remote.Enabled) };

    private async Task HomeUseItsScreensAsync(HomePc p)
    {
        if (p.Friend && p.Saved != null) await AskToConnectAsync(p.Saved, p.Here, "screens");
        else await HomeRequestAsync(p, "use");
    }

    private Task HomeBeItsScreensAsync(HomePc p) =>
        StartScreensAsync(PcFor(p), p.Here, null, p.Friend ? null : Request("give"));

    private void HomeControl(HomePc p)
    {
        if (p.Viewer != null)
        {
            if (p.Viewer.WindowState == WindowState.Minimized) p.Viewer.WindowState = WindowState.Normal;
            p.Viewer.Activate();
            return;
        }
        var k = PcFor(p);
        _ = ConnectToPcAsync(p.Here?.Host ?? k.Host, p.Here?.Port ?? k.Port, p.Id, p.Friend ? null : Request("control"));
    }

    /// <summary>
    /// A request that needs no session there (1.5.0): "friend", or "use" (it shows this PC's screens: it connects
    /// back here and is let in without asking, for a few minutes). One question there, with "Also be friends".
    /// </summary>
    private async Task HomeRequestAsync(HomePc p, string mode)
    {
        var k = PcFor(p);
        string name = p.Name;
        Hint(mode == "friend" ? $"Asking {name} to be friends… (someone there has to accept)"
            : $"Asking {name} to show this PC's screens… (someone there has to accept)");
        string host = p.Here?.Host ?? k.Host;
        int port = p.Here?.Port ?? k.Port;
        string? rk = k.RemoteKey;
        async Task<PcClient> Open()
        {
            if (host.Length > 0)
            {
                try { return await PcClient.ConnectAsync(host, port, k.Fingerprint, CancellationToken.None); }
                catch when (rk != null) { /* not here: over the internet */ }
            }
            if (rk == null) throw new InvalidOperationException($"{name} isn't on this network.");
            return await PcClient.ConnectRemoteAsync(rk, k.Fingerprint, CancellationToken.None);
        }
        PcClient? pc = null;
        try
        {
            pc = await Open();
            if (pc.PcId != p.Id) throw new InvalidOperationException($"Another PC answered at {name}'s address. Search again (↻).");
            string? key = k.PasswordKey;
            while (true)
            {
                if (mode == "use") A.Host.ExpectPeer(pc.PcId, pc.Fingerprint, TimeSpan.FromMinutes(3));
                var err = await pc.LoginAsync(key, pc.Link == "Internet" ? rk : null, request: Request(mode));
                if (err == null) break;
                await pc.DisposeAsync();
                pc = null;
                if (err != "password") throw new InvalidOperationException(err);
                string? pw = AskPassword(name, wrong: key != null);
                if (pw == null) { Hint(""); return; }
                key = PcClient.PasswordKey(p.Id, pw);
                pc = await Open();
            }
            if (pc.RequestReply is not { } r)
            {
                Hint($"{name} needs PC Remote 1.5 or newer for this. Update it there, or use Control it.");
                return;
            }
            bool ok = r.TryGetProperty("ok", out var okv) && okv.ValueKind == JsonValueKind.True;
            bool friend = r.TryGetProperty("friend", out var fv) && fv.ValueKind == JsonValueKind.True;
            if (!ok)
            {
                Hint(PcClient.Str(r, "reason") is { Length: > 0 } why ? why : $"{name} didn't accept.");
                return;
            }
            lock (A.Settings)
            {
                var saved = A.Settings.RememberPc(pc.PcId, pc.Fingerprint);
                if (saved.Name.Length == 0) saved.Name = pc.PcName;
                if (p.Here != null) { saved.Host = p.Here.Host; saved.Port = p.Here.Port; }
                saved.PasswordKey = pc.NeedsPassword ? key : null;
                saved.LastUsed = DateTime.Now;
                A.Settings.Save();
            }
            if (friend) SaveFriendCard(r, pc, p.Here?.Host);
            Hint(mode == "friend" ? $"You and {name} are friends now."
                : $"{name} accepted: its monitors become this PC's screens in a moment." + (friend ? $" You're friends now too." : ""));
            if (mode == "use") AddActivity($"{name} is using its monitors as this PC's screens");
        }
        catch (Exception ex)
        {
            Hint(ex is TimeoutException ? $"{name} didn't answer."
                : ex is System.Net.WebSockets.WebSocketException or System.Net.Sockets.SocketException ? $"Couldn't reach {name}. Is PC Remote running there?"
                : ex.Message);
            Log.Write($"Home: {mode} request to {name} failed: {ex.Message}");
        }
        finally
        {
            if (pc != null) await pc.DisposeAsync();
            RenderPcLists();
            RenderWhoConnected();
        }
    }

    /// <summary>Saves the other PC's card when it says we're friends (only its own, with the key it connected with).</summary>
    private void SaveFriendCard(JsonElement card, PcClient pc, string? host)
    {
        if (Friends.IdOf(card) != pc.PcId) return;
        string fp = PcClient.Str(card, "fp");
        if (pc.Fingerprint.Length > 0 && !string.Equals(fp, pc.Fingerprint, StringComparison.OrdinalIgnoreCase)) return;
        bool was = Friends.IsFriend(A.Settings, pc.PcId);
        Friends.Save(A.Settings, card, host);
        if (!was) AddActivity($"Friends with {pc.PcName}");
    }

    /// <summary>After signing in somewhere: kept in My PCs, and its card saved when the answer there was "also be friends".</summary>
    private void AfterSignedIn(PcClient pc, string? host)
    {
        lock (A.Settings)
        {
            var k = A.Settings.RememberPc(pc.PcId, pc.Fingerprint);
            if (k.Name.Length == 0) k.Name = pc.PcName;
            if (host is { Length: > 0 } && k.Host.Length == 0) k.Host = host;
            A.Settings.Save();
        }
        if (pc.Welcome.ValueKind == JsonValueKind.Object && pc.Welcome.TryGetProperty("card", out var card) && card.ValueKind == JsonValueKind.Object)
        {
            SaveFriendCard(card, pc, host);
            Dispatcher.BeginInvoke(() => { RenderPcLists(); RenderWhoConnected(); });
        }
    }

    /// <summary>
    /// "Use its screens" was accepted here for a PC that asked (1.5.0): connect to it (it expects this PC, so no
    /// question or password there) and show its screens on the monitors chosen.
    /// </summary>
    private async Task StartScreensForRequestAsync(ClientSession s, string who, string address, ScreensChoice choice)
    {
        string id = Services.RemoteHost.PcIdOf(s.PhoneId);
        JsonElement card = s.Request is { } rq && rq.TryGetProperty("card", out var c) && c.ValueKind == JsonValueKind.Object ? c : default;
        int port = card.ValueKind == JsonValueKind.Object && card.TryGetProperty("p", out var pp) && pp.TryGetInt32(out var pv) && pv is > 0 and < 65536
            ? pv : AppSettings.DefaultPort;
        string rk = card.ValueKind == JsonValueKind.Object ? PcClient.Str(card, "rk") : "";
        KnownPc k;
        lock (A.Settings)
        {
            k = A.Settings.RememberPc(id, s.PcKey);
            if (k.Name.Length == 0) k.Name = who;
            if (!s.IsRemote && address.Length > 0) { k.Host = address; k.Port = port; }
            if (rk.Length >= 40) k.RemoteKey = rk;
            A.Settings.Save();
        }
        Hint($"Connecting to {who}…");
        try
        {
            var pc = await OpenSignedInAsync(k, null, expected: true);
            if (!string.Equals(pc.Fingerprint, s.PcKey, StringComparison.OrdinalIgnoreCase))
            {
                await pc.DisposeAsync();
                throw new System.Security.Cryptography.CryptographicException($"The PC that answered isn't the {who} that asked.");
            }
            Hint("");
            AfterSignedIn(pc, s.IsRemote ? null : address);
            await ScreensSession.StartAsync(pc, (n, secret) => OpenSignedInAsync(k, null, (n, secret), expected: true), choice);
            RenderHomePcs();
        }
        catch (OperationCanceledException) { Hint(""); }
        catch (Exception ex)
        {
            Hint(ex is TimeoutException ? $"{who} didn't answer." : ex.Message);
            Log.Write($"Screens: showing {who}'s screens (its request) failed: {ex.Message}");
        }
    }

    private async Task HomeSendFilesAsync(HomePc p)
    {
        if (p.Viewer != null) { p.Viewer.PickAndSendFiles(); return; }
        var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = $"Send files to {p.Name}" };
        if (dlg.ShowDialog(this) != true) return;
        if (p.Into?.CanReceiveFiles == true) { await SendFilesAsync(p.Into, dlg.FileNames); return; }

        // Not connected: sign in just for the files (asked there like any connection unless it's a friend).
        PcClient? pc = null;
        try
        {
            Hint($"Connecting to {p.Name}…");
            pc = await OpenSignedInAsync(PcFor(p), p.Here);
            AfterSignedIn(pc, p.Here?.Host);
            var sender = new FileSender(pc);
            pc.Message += sender.OnMessage;
            int sent = 0;
            foreach (var path in dlg.FileNames.Where(System.IO.File.Exists))
            {
                string name = System.IO.Path.GetFileName(path);
                var r = await sender.SendAsync(path, new Progress<int>(v => Hint($"Sending {name} to {p.Name}: {v}%")));
                if (r != null) { Hint($"Couldn't send {name}: {r}"); return; }
                sent++;
            }
            Hint(sent == 1 ? $"Sent to {p.Name}." : $"Sent {sent} files to {p.Name}.");
            AddActivity($"Sent {sent} file{(sent == 1 ? "" : "s")} to {p.Name}");
        }
        catch (OperationCanceledException) { Hint(""); }
        catch (Exception ex)
        {
            Hint(ex is TimeoutException ? $"{p.Name} didn't answer." : ex.Message);
            Log.Write($"Home: sending files to {p.Name} failed: {ex.Message}");
        }
        finally { if (pc != null) await pc.DisposeAsync(); }
    }

    private void HomeRename(HomePc p)
    {
        var box = new TextBox { Text = p.Name, Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(6, 4, 6, 4) };
        var ok = new Button { Content = "Rename", Style = (Style)FindResource("Primary"), IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var body = new StackPanel { Margin = new Thickness(20) };
        body.Children.Add(Text($"Name for {p.Here?.Name ?? p.Saved?.Name ?? p.Name} on this PC (empty: its own name)", "Fg", bold: true));
        body.Children.Add(box);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        body.Children.Add(buttons);
        var dlg = new Window
        {
            Title = "PC Remote", Owner = this, Width = 380, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = B("Card"), Content = body, Icon = Icon,
        };
        ok.Click += (_, _) => dlg.DialogResult = true;
        dlg.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        if (dlg.ShowDialog() != true) return;
        string name = box.Text.Trim();
        lock (A.Settings)
        {
            var k = A.Settings.RememberPc(p.Id, p.Saved?.Fingerprint ?? "");
            if (k.Name.Length == 0) k.Name = p.Here?.Name ?? p.Name;
            if (p.Here != null && k.Host.Length == 0) { k.Host = p.Here.Host; k.Port = p.Here.Port; }
            k.Nickname = name.Length == 0 || name == k.Name ? null : name[..Math.Min(name.Length, 60)];
            A.Settings.Save();
        }
        RenderPcLists();
    }

    private void HomeForget(HomePc p)
    {
        if (p.Saved != null)
        {
            if (MessageBox.Show(this, $"Forget {p.Name}?" + (p.Friend ? " You stop being friends." : "") +
                    " Its saved address, password and invite are removed from this PC.", "PC Remote",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            if (p.Friend) Friends.Remove(A.Settings, p.Id);
            lock (A.Settings)
            {
                A.Settings.KnownPcs.RemoveAll(x => x.Id == p.Id);
                A.Settings.Save();
            }
            AddActivity($"Forgot {p.Name}");
        }
        // Off the list until it's found again (↻).
        var found = new Dictionary<string, FoundPc>(_found);
        found.Remove(p.Id);
        _found = found;
        RenderPcLists();
        RenderWhoConnected();
    }
}
