using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PcRemote.Services;

/// <summary>The answer to "allow this device?" on the PC.</summary>
public enum Approval { No, Once, Trust }

/// <summary>
/// Transport-independent protocol handler. Every message is a small JSON object with a "t" (type) field.
/// See docs/PROTOCOL.md.
/// </summary>
public sealed class RemoteHost
{
    public const int ProtocolVersion = 2;

    private readonly ConcurrentDictionary<int, ClientSession> _sessions = new();

    public RemoteHost(AppSettings settings)
    {
        Settings = settings;
        Unlock = new Unlock.UnlockFeature(settings);
        Remote = new Remote.RemoteAccess(settings, this);
        RegeneratePairToken();
        // 1.5.2: while locked (and lock-screen control is on) screen pictures come from the lock screen itself.
        Video.FrameGrabber.LockScreenSource = mon => Locked && Unlock.LockInputActive ? Unlock.LockShot(mon, 1920, 75) : null;
        // Tell phones when the PC locks/unlocks, so they can offer "Unlock PC".
        Microsoft.Win32.SystemEvents.SessionSwitch += (_, e) =>
        {
            if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionLock) SetLocked(true);
            else if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock) SetLocked(false);
        };
        Extra.Changed += () => SessionsChanged?.Invoke();
        if (TestSwitch("PCREMOTE_TEST_LOCKED") == "1") SetLocked(true);
        if (TestSwitch("PCREMOTE_TEST_PHONEVIEW") is { Length: > 0 } viewPid) WantPhoneView(viewPid); // tests/pc/phoneview.mjs: as if View phone was clicked // tests only (tests/pc/lockview.mjs)
        Focus.FocusChanged += text => _ = BroadcastAsync(new { t = "focus", text });

        // Num Lock: phones show the number pad's digits or its Home / arrows / PgUp… to match, and light the Num key.
        _numLock = NumLockOn;
        _lockTimer = new Timer(_ =>
        {
            bool on = NumLockOn;
            if (on == _numLock) return;
            _numLock = on;
            _ = BroadcastAsync(new { t = "locks", num = on });
        }, null, 500, 400);
        _blockedTimer = new Timer(_ => CheckBlocked(), null, Timeout.Infinite, Timeout.Infinite);
        SessionsChanged += () =>
        {
            bool any = Sessions.Count > 0;
            _lastBlocked = null; // so a newly connected phone hears the current state too
            if (any) Focus.Start(); else Focus.Stop();
            _blockedTimer.Change(any && !AdminCheck.IsElevated ? 0 : Timeout.Infinite, 700);
        };
    }

    private readonly Timer _blockedTimer;
    private string? _lastBlocked;

    /// <summary>Tells phones when an administrator window (e.g. Task Manager) is in front and ignoring their input.</summary>
    private void CheckBlocked()
    {
        string? blocked;
        try { blocked = AdminCheck.BlockedForegroundWindow(); } catch { return; }
        if (blocked == _lastBlocked) return;
        _lastBlocked = blocked;
        _ = BroadcastAsync(new { t = "blocked", app = blocked });
    }

    public Unlock.UnlockFeature Unlock { get; }

    /// <summary>Is the PC on its lock screen right now.</summary>
    public bool Locked { get; private set; }

    private async void SetLocked(bool on)
    {
        Locked = on;
        if (on) await Unlock.RefreshStatusAsync(); // is lock-screen control on?
        _ = BroadcastAsync(new { t = "locked", on, lockInput = on && Unlock.LockInputActive });
    }

    /// <summary>Tells phones when a text field on the PC gets focus, so they can pop up their keyboard.</summary>
    public FocusWatcher Focus { get; } = new();

    private bool _numLock;
    private readonly Timer _lockTimer;

    private static bool NumLockOn => (GetKeyState(0x90) & 1) != 0;

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern short GetKeyState(int vk);

    /// <summary>Windows Settings pages a phone may open (a fixed list: nothing else can be started this way).</summary>
    private static readonly Dictionary<string, string> SettingsPages = new()
    {
        ["network"] = "ms-settings:network",
        ["bluetooth"] = "ms-settings:bluetooth",
        ["display"] = "ms-settings:display",
        ["sound"] = "ms-settings:sound",
    };

    private static void OpenSettingsPage(string page)
    {
        if (!SettingsPages.TryGetValue(page, out var uri)) return;
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Write($"Couldn't open Settings › {page}: {ex.Message}"); }
    }

    private Task BroadcastAsync(object message) =>
        Task.WhenAll(Sessions.Select(s => s.SendJsonAsync(message)));

    public AppSettings Settings { get; }
    public InputService Input { get; } = new();
    public ExtraScreenManager Extra { get; } = new();
    public Remote.RemoteAccess Remote { get; private set; } = null!;
    private Transfers? _transfers;
    public Transfers Transfers => _transfers ??= new Transfers(Settings);

    /// <summary>A viewer copied text: put it on this PC's clipboard (set by the window, which owns the clipboard).</summary>
    public Action<string>? ClipboardFromViewer { get; set; }

    /// <summary>A phone shared a link or text with this PC (who, text); the window puts it on the clipboard.</summary>
    public Action<string, string>? TextFromPhone { get; set; }

    // ---- View phone (1.6.0): a trusted phone shows its screen here. The person at this PC asks for it (View phone,
    // which makes a code); only that phone, and only within the code's lifetime, may then start sharing.
    private readonly ConcurrentDictionary<string, DateTime> _phoneViewWanted = new();
    public void WantPhoneView(string phoneId) => _phoneViewWanted[phoneId] = DateTime.UtcNow + PcRemote.Services.Remote.ConnectCode.Lifetime + TimeSpan.FromMinutes(2);
    public void CancelPhoneView(string phoneId) => _phoneViewWanted.TryRemove(phoneId, out _);

    /// <summary>Opens the window for a phone that starts sharing (on the UI thread); null if it can't.</summary>
    public Func<ClientSession, int, int, Viewer.PhoneViewWindow?>? OpenPhoneView { get; set; }

    private async Task OnPhoneView(ClientSession s, JsonElement msg)
    {
        if (!Bool(msg, "on"))
        {
            var w = s.PhoneView;
            s.PhoneView = null;
            if (w != null) { _ = w.Dispatcher.BeginInvoke(() => w.PhoneEnded($"{s.DeviceName} stopped sharing its screen.")); Log.Write($"{s.DeviceName} stopped sharing its screen"); }
            return;
        }
        KnownPhone? k;
        lock (Settings) k = Settings.KnownPhones.FirstOrDefault(p => p.PhoneId == s.PhoneId);
        bool trusted = k is { RemoteAllowed: true } or { MyPhone: true } && !s.PhoneId.StartsWith("pc-");
        bool asked = _phoneViewWanted.TryRemove(s.PhoneId, out var until) && until > DateTime.UtcNow;
        var win = trusted && asked && s.PhoneView == null ? OpenPhoneView?.Invoke(s, (int)Num(msg, "w"), (int)Num(msg, "h")) : null;
        if (win == null)
        {
            await s.SendJsonAsync(new { t = "pv", on = false, reason = !trusted
                ? "Only trusted phones can show their screen on this PC."
                : "This PC didn't ask to see your screen. On the PC, click View phone next to this phone to get a code." });
            return;
        }
        s.PhoneView = win;
        Log.Write($"Showing {s.DeviceName}'s screen");
    }

    /// <summary>A binary packet from a phone (its screen, while it shares it here).</summary>
    public void HandleFrame(ClientSession s, byte[] packet)
    {
        if (s.Authenticated) s.PhoneView?.OnPacket(packet);
    }

    /// <summary>Sends one file to a connected device; null when it was saved there, else why not.</summary>
    public Task<string?> SendFileAsync(ClientSession s, string path, IProgress<int>? percent = null)
    {
        if (!s.CanReceiveFiles) return Task.FromResult<string?>("That device can't receive files (update PC Remote on it).");
        s.FilesOut ??= new Viewer.FileSender(m => s.SendJsonAsync(m));
        return s.FilesOut.SendAsync(path, percent);
    }

    /// <summary>The files (and folders) copied on this PC right now, read from its clipboard (set by the window).</summary>
    public Func<string[]>? CopiedFiles { get; set; }

    /// <summary>Most files one "Get copied files" sends.</summary>
    public const int MaxCopiedFiles = 200;

    /// <summary>Files were copied here (or the clipboard moved on: n = 0): tells viewers that share the clipboard.</summary>
    public Task SendCopiedFilesNoticeAsync(string[] paths)
    {
        var files = paths.Where(System.IO.File.Exists).ToArray();
        int folders = paths.Count(System.IO.Directory.Exists);
        return Task.WhenAll(Sessions.Where(s => s.WantsClipboard && s.CanReceiveFiles).Select(s => s.SendJsonAsync(new
        {
            t = "clipfiles", n = files.Length, folders, names = files.Take(3).Select(System.IO.Path.GetFileName).ToArray(),
            bytes = files.Sum(f => { try { return new System.IO.FileInfo(f).Length; } catch { return 0L; } }),
        })));
    }

    /// <summary>
    /// A viewer asked for the files copied on this PC ("getfiles"): answers how many it sends, then sends them one
    /// after another the same way as Send files, and ends with "getfiles" done = true.
    /// </summary>
    private async Task SendCopiedFilesAsync(ClientSession s)
    {
        string[] copied = [];
        try { copied = CopiedFiles?.Invoke() ?? []; } catch (Exception ex) { Log.Write($"Copied files: {ex.Message}"); }
        var files = copied.Where(System.IO.File.Exists).Take(MaxCopiedFiles).ToArray();
        int folders = copied.Count(System.IO.Directory.Exists);
        string? reason = !s.CanReceiveFiles ? "Update PC Remote on this PC to get files." :
            files.Length > 0 ? null :
            folders > 0 ? "Folders can't be sent. Zip the folder first (right-click › Compress to ZIP file) and copy the ZIP." :
            $"Nothing copied on {Settings.PcName}. Select files there in File Explorer, press Ctrl+C, then try again.";
        await s.SendJsonAsync(new { t = "getfiles", n = reason == null ? files.Length : 0, folders, reason });
        if (reason != null) return;
        Log.Write($"Sending {files.Length} copied file(s) to {s.DeviceName}");
        int sent = 0;
        string? failed = null;
        foreach (var path in files)
        {
            var r = await SendFileAsync(s, path);
            if (r == null) sent++;
            else failed ??= $"{System.IO.Path.GetFileName(path)}: {r}";
            if (!Sessions.Contains(s)) return; // it disconnected
        }
        await s.SendJsonAsync(new { t = "getfiles", done = true, sent, failed });
    }

    /// <summary>1.5.1: pictures and files from a PC that is this PC's screens, for the clipboard here (who, paths, picture).</summary>
    public Action<string, string[], bool>? ClipboardFilesFromViewer { get; set; }

    /// <summary>1.5.1: the picture copied here, saved for "getclipimg".</summary>
    public string? ClipboardImagePath { get; set; }

    /// <summary>1.5.1: a picture was copied here: PCs that are this PC's screens fetch it.</summary>
    public Task SendClipboardImageReadyAsync() =>
        Task.WhenAll(Sessions.Where(s => s.WantsClipboard && s.ScreensMode).Select(s => s.SendJsonAsync(new { t = "clipimgready" })));

    /// <summary>Sends text copied on this PC to the viewers that share the clipboard.</summary>
    public Task SendClipboardAsync(string text) =>
        Task.WhenAll(Sessions.Where(s => s.WantsClipboard).Select(s => s.SendJsonAsync(new { t = "clip", text })));

    /// <summary>Asks the person at the PC whether a phone may connect over the internet (set by the window).</summary>

    /// <summary>Another PC asks to be friends (its name); the window asks the person here (set by the window).</summary>
    public Func<ClientSession, string, Task<bool>>? ApproveFriend { get; set; }

    /// <summary>A friend asks this PC to connect to it (its id, its name); set by the window.</summary>
    public Action<string, string, string>? AskedToConnect { get; set; }

    /// <summary>1.5.1: a friend's "asks you to connect" question is open on this PC now (by its id).</summary>
    public Func<string, bool>? AskOpen { get; set; } // (id, name, mode: "" or "screens")

    /// <summary>
    /// "Send to my phone": shows [text] on the phones marked as mine. Connected ones get it right away; the others
    /// find it on the meeting point when PC Remote is next open on them (needs access from anywhere).
    /// </summary>
    public async Task<(int Live, int Posted)> SendToMyPhonesAsync(string title, string text)
    {
        List<KnownPhone> mine;
        lock (Settings) mine = Settings.KnownPhones.Where(p => p.MyPhone).ToList();
        int live = 0, posted = 0;
        foreach (var p in mine)
        {
            var now = Sessions.Where(s => s.PhoneId == p.PhoneId).ToList();
            // 1.5.1: each send gets 10 s (a phone that was disconnecting used to hang this); none arrived: posted instead.
            int sentLive = 0;
            foreach (var s in now)
            {
                try { await s.SendJsonAsync(new { t = "share", title, text, n = Settings.PcName }).WaitAsync(TimeSpan.FromSeconds(10)); sentLive++; }
                catch (Exception ex) { Log.Write($"Send to my phone: {p.Name} didn't take it ({ex.GetType().Name}); posting it instead"); }
            }
            if (sentLive > 0) live++;
            else if (await Remote.PostToPhoneAsync(p.PhoneId, new System.Text.Json.Nodes.JsonObject { ["t"] = "share", ["title"] = title, ["text"] = text }))
            {
                posted++;
            }
        }
        return (live, posted);
    }

    /// <summary>
    /// The internet link key for My phone and trusted phones while access from anywhere is on, else null.
    /// With it the phone finds "Send to my phone" messages and invites, and can reach this PC from other networks,
    /// even if it connected without scanning a code that carries the key.
    /// </summary>
    private string? LinkKeyFor(string phoneId)
    {
        if (phoneId.Length == 0 || phoneId.StartsWith("pc-")) return null; // PCs get it with their friend card
        KnownPhone? k;
        lock (Settings) k = Settings.KnownPhones.FirstOrDefault(p => p.PhoneId == phoneId);
        return k is { RemoteAllowed: true } or { MyPhone: true } ? Remote.KeyText : null;
    }

    /// <summary>Gives the link key to connected phones that just became trusted / My phone, or when access from
    /// anywhere was turned on.</summary>
    public async Task ShareLinkKeysAsync()
    {
        foreach (var s in Sessions.Where(x => x.Authenticated).ToList())
        {
            var rk = LinkKeyFor(s.PhoneId);
            if (rk == null) continue;
            try { await s.SendJsonAsync(new { t = "rk", rk }); } catch { /* gone */ }
        }
    }

    /// <summary>A friend was added (My PCs changes).</summary>
    public event Action? FriendsChanged;

    private async Task OnFriend(ClientSession s, JsonElement card)
    {
        string id = Friends.IdOf(card);
        // The card must be the signed-in PC's own (its sign-in id is "pc-" + its id).
        if (id.Length == 0 || s.PhoneId != "pc-" + id || !string.Equals(Str(card, "fp"), s.PcKey, StringComparison.OrdinalIgnoreCase))
        {
            await s.SendJsonAsync(new { t = "friend", ok = false, reason = "That PC's card doesn't match." });
            return;
        }
        bool ok = Friends.IsFriend(Settings, id);
        if (!ok && TestSwitch("PCREMOTE_TEST_FRIEND_APPROVE") is { } answer) ok = answer == "yes"; // tests only
        else if (!ok && ApproveFriend != null)
        {
            Log.Write($"Friends: {s.DeviceName} asks to be friends");
            try { ok = await ApproveFriend(s, Str(card, "n")).WaitAsync(TimeSpan.FromSeconds(90)); }
            catch (TimeoutException) { ok = false; }
        }
        if (!ok)
        {
            await s.SendJsonAsync(new { t = "friend", ok = false, reason = "Not accepted on the other PC." });
            return;
        }
        Friends.Save(Settings, card, s.IsRemote ? null : s.Address);
        var reply = Friends.MyCard(Settings, Remote.Enabled);
        reply["t"] = "friend";
        reply["ok"] = true;
        await s.SendJsonAsync(reply);
        FriendsChanged?.Invoke();
    }

    /// <summary>One-time-ish secret embedded in the "connect" QR code; lets a phone that scanned it skip the password.</summary>
    public string PairToken { get; private set; } = "";

    public IReadOnlyCollection<ClientSession> Sessions => _sessions.Values.Where(s => s.Authenticated).ToList();

    public event Action? SessionsChanged;

    public void RegeneratePairToken() => PairToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();

    public void Register(ClientSession s)
    {
        _sessions[s.Id] = s;
        // 1.5.1: a connection that never signs in (no "auth" within 20 s) is closed, so nobody can hold connections
        // open here. One that signed in and waits for "allow?" isn't affected.
        _ = Task.Delay(TimeSpan.FromSeconds(20)).ContinueWith(_ =>
        {
            if (!s.AuthStarted && _sessions.ContainsKey(s.Id)) { Log.Write($"Closed a connection from {s.Address} that didn't sign in"); s.Close(); }
        });
    }

    // 1.5.1 password guessing: wrong passwords counted per address across connections; 5 wrong = that address waits
    // 5 minutes (10, 20… up to an hour if it goes on). "Don't allow" = that address isn't asked about for 3 minutes;
    // only one "allow?" question at a time per address.
    private readonly ConcurrentDictionary<string, (int Fails, DateTime Until)> _guesses = new();
    private readonly ConcurrentDictionary<string, DateTime> _refusedUntil = new();
    private readonly ConcurrentDictionary<string, byte> _askingFrom = new();

    private static string AddressKey(ClientSession s) => s.Address.Length > 0 ? s.Address : s.Transport;

    public void Unregister(ClientSession s)
    {
        ReleaseHeldKeys(s);
        s.StreamCts?.Cancel();
        foreach (var further in _sessions.Values.Where(x => x.CompanionOf == s)) further.Close(); // its other screens go too
        Extra.SessionLost(s);
        Transfers.SessionGone(s);
        s.Audio?.Dispose();
        s.Audio = null;
        if (s.PhoneView is { } pv) { s.PhoneView = null; pv.Dispatcher.BeginInvoke(() => pv.PhoneEnded($"{s.DeviceName} disconnected.")); }
        // The 10 minutes of a "this time" device count from when it left.
        if (s.Authenticated && s.PhoneId.Length > 0 && _allowedRecently.ContainsKey(s.PhoneId)) _allowedRecently[s.PhoneId] = DateTime.UtcNow;
        if (_sessions.TryRemove(s.Id, out _) && s.Authenticated) SessionsChanged?.Invoke();
    }

    public void DisconnectAll()
    {
        foreach (var s in _sessions.Values) s.Close();
    }

    public async Task HandleAsync(ClientSession s, ReadOnlyMemory<byte> utf8Json)
    {
        JsonElement msg;
        try { msg = JsonDocument.Parse(utf8Json).RootElement; }
        catch (JsonException) { return; }

        string type = Str(msg, "t");
        try
        {
            if (!s.Authenticated)
            {
                switch (type)
                {
                    case "hi": await OnHello(s, msg); break;
                    case "auth" when s.Secure != null: await OnAuth(s, msg); break; // never accept credentials in the clear
                    case "ping": await s.SendJsonAsync(new { t = "pong" }); break;
                }
                return;
            }

            if (type is not ("ping" or "ack" or "bye" or "wins")) s.LastActivity = DateTime.Now;

            // PC locked + lock-screen control on: mouse/keyboard go to the helper on the lock screen
            // (through the SYSTEM service). Only over an encrypted connection: the PIN may be typed here.
            // Over the internet only from a friend PC that proved its key (1.5.2: sign in from another PC).
            if (Locked && s.Secure != null && (!s.IsRemote || IsProvenPc(s)) && type is "m" or "b" or "w" or "txt" or "k" or "kd" or "ku" or "a" && Unlock.LockInputActive)
            {
                if (type == "a")
                {
                    var mon = ScreenCapture.GetMonitor(s.StreamDevice);
                    double ax = Math.Clamp(Num(msg, "x"), 0, 1), ay = Math.Clamp(Num(msg, "y"), 0, 1);
                    await Unlock.ForwardLockInputAsync(JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        t = "abs",
                        x = mon.X + (int)Math.Round(ax * (mon.Width - 1)),
                        y = mon.Y + (int)Math.Round(ay * (mon.Height - 1)),
                    }));
                }
                else await Unlock.ForwardLockInputAsync(utf8Json);
                return;
            }

            switch (type)
            {
                case "m": s.LastTouchpadMove = DateTime.Now; Input.MoveRelative(Num(msg, "dx"), Num(msg, "dy")); break;
                case "b":
                    if (msg.TryGetProperty("mods", out var mods)) ReleaseStrayModifiers(s, mods);
                    Input.Button(Str(msg, "b", "l"), Str(msg, "a", "click"));
                    s.NudgePicture();
                    break;
                // "Be its screens" with that PC's mouse (1.4.0): pixel steps, its own pointer speed already applied.
                case "mp":
                {
                    int dx = Math.Clamp((int)Num(msg, "dx"), -4000, 4000), dy = Math.Clamp((int)Num(msg, "dy"), -4000, 4000);
                    // 1.5.1: past the side facing that PC: its mouse and keyboard go back to it.
                    if (s.EdgeSide.Length > 0 && Input.PastOuterEdge(dx, s.EdgeSide, out double fy)) await s.SendJsonAsync(new { t = "xsedge", y = fy });
                    else Input.MovePixels(dx, dy);
                    break;
                }
                case "xsedgeset" when s.CompanionOf == null:
                    s.EdgeSide = Str(msg, "side") is "left" or "right" ? Str(msg, "side") : "";
                    break;
                case "xsenter" when s.CompanionOf == null && s.EdgeSide.Length > 0:
                    Input.EnterAtEdge(s.EdgeSide, Num(msg, "y"));
                    break;
                case "w": Input.Scroll((int)Num(msg, "dx"), (int)Num(msg, "dy")); break;
                case "txt": Input.TypeText(Str(msg, "v")); break;
                case "k": Input.PressKey(Str(msg, "k"), StrArray(msg, "mods")); break;
                // From another PC's keyboard: "vk" (virtual-key code) and "ext" (extended key) instead of a name.
                case "kd" when msg.TryGetProperty("vk", out _): HoldKey(s, (ushort)Num(msg, "vk"), Bool(msg, "ext"), true); break;
                case "ku" when msg.TryGetProperty("vk", out _): HoldKey(s, (ushort)Num(msg, "vk"), Bool(msg, "ext"), false); break;
                case "kd": Input.KeyState(Str(msg, "k"), true); break;
                case "ku": Input.KeyState(Str(msg, "k"), false); break;
                case "a": s.LastTouchpadMove = DateTime.Now; OnAbsolute(s, msg); break; // pointer first while dragging; picture follows on release
                case "scr": await OnScreen(s, msg); break;
                case "ack":
                    if (s.StreamIsVideo) { if (s.VideoCredits.CurrentCount < s.VideoWindow) try { s.VideoCredits.Release(); } catch (SemaphoreFullException) { } }
                    else if (s.FrameAck.CurrentCount < s.PicturesInFlight) try { s.FrameAck.Release(); } catch (SemaphoreFullException) { }
                    break;
                case "kf": s.KeyframeRequested = true; s.NudgePicture(); break; // the phone's video decoder needs a full picture
                // Turning it on may wait for the user to approve a driver install on the PC; don't block other input meanwhile.
                case "xs": _ = Task.Run(() => OnExtraScreen(s, msg)); break;
                case "wins": await OnListWindows(s); break;
                case "movewin": await OnMoveWindow(s, msg); break;
                case "power": await OnPower(s, Str(msg, "do")); break;
                // Unlocking the PC only works from the same network (or Bluetooth), never over the internet.
                case "unlock_enroll" or "unlock_challenge" or "unlock" or "unlock_remove" when s.IsRemote:
                    await s.SendJsonAsync(new { t = type, ok = false, error = "Unlocking only works on the same network as the PC.", reason = "Unlocking only works on the same network as the PC." });
                    break;
                case "settings": OpenSettingsPage(Str(msg, "page")); break;
                // Friend PCs (Services/Friends.cs): only from another PC that signed in.
                case "friend" when IsProvenPc(s): _ = Task.Run(() => OnFriend(s, msg)); break;
                case "ask" when IsProvenPc(s):
                {
                    string askId = PcIdOf(s.PhoneId);
                    bool friend = Friends.IsFriend(Settings, askId);
                    // 1.5.1: its question is still open here: not another one ("already asked").
                    bool already = friend && AskOpen?.Invoke(askId) == true;
                    if (friend && !already) AskedToConnect?.Invoke(askId, s.DeviceName, Str(msg, "mode"));
                    await s.SendJsonAsync(new { t = "ask", ok = friend, already });
                    break;
                }
                case "unlock_enroll": await s.SendJsonAsync(await Unlock.EnrollAsync(s, Str(msg, "pub"))); break;
                case "unlock_challenge": await s.SendJsonAsync(await Unlock.ChallengeAsync(s)); break;
                case "unlock": await s.SendJsonAsync(await Unlock.UnlockAsync(s, Str(msg, "sig"), Settings.DeviceId)); break;
                case "unlock_remove": await s.SendJsonAsync(await Unlock.RemoveAsync(s)); break;
                case "ping": await s.SendJsonAsync(new { t = "pong" }); break;
                case "bye": s.Close(); break;
                // Files and clipboard (PC viewer).
                // Not awaited (1.5.0): "receive files?" may be open for a while; the rest of this device's input goes on.
                case "file": _ = Task.Run(() => Transfers.OnStartAsync(s, msg)); break;
                // Tests only (PCREMOTE_TEST_SEND_BACK=1): send a file just received back to the viewer that sent it.
                case "testsendback" when TestSwitch("PCREMOTE_TEST_SEND_BACK") == "1":
                    _ = Task.Run(() => SendFileAsync(s, System.IO.Path.Combine(Transfers.Folder, Transfers.SafeName(Str(msg, "name")))));
                    break;
                // Replies to files this PC sends to the device.
                case "fack" or "fdone": s.FilesOut?.OnMessage(msg); break;
                // A viewer asks for the files copied on this PC (its menu › Get copied files, 1.3.7).
                case "getfiles": _ = Task.Run(() => SendCopiedFilesAsync(s)); break;
                // 1.5.1 shared clipboard with a PC that is this PC's screens: its copied pictures and files arrive as
                // files, then go on the clipboard here; a picture copied here is fetched by it.
                case "xsclipdone" when s.ScreensMode && s.WantsClipboard:
                {
                    string[] paths;
                    lock (s.ClipSaved) { paths = s.ClipSaved.TakeLast(Math.Clamp((int)Num(msg, "n"), 0, MaxCopiedFiles)).ToArray(); s.ClipSaved.Clear(); }
                    if (paths.Length > 0) ClipboardFilesFromViewer?.Invoke(s.DeviceName, paths, Bool(msg, "image"));
                    break;
                }
                case "getclipimg" when s.WantsClipboard:
                    if (ClipboardImagePath is { } img && System.IO.File.Exists(img)) _ = Task.Run(() => SendFileAsync(s, img));
                    else await s.SendJsonAsync(new { t = "getclipimg", reason = "Nothing to get." });
                    break;
                // "Use its screens" (1.3.8): a PC showing this PC's extra screens. xsjoin: a secret for its further
                // screen connections; xsstate: on / paused (the bar here shows it and can pause it).
                case "xsjoin" when IsProvenPc(s) && s.CompanionOf == null:
                    s.CompanionToken ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                    await s.SendJsonAsync(new { t = "xsjoin", ct = s.CompanionToken });
                    break;
                case "xsstate" when s.CompanionOf == null:
                    s.ScreensMode = Bool(msg, "on");
                    s.ScreensPaused = Bool(msg, "paused");
                    s.ScreensInput = Bool(msg, "input");
                    s.ScreensEdge = Str(msg, "edge");
                    s.Screens = msg.TryGetProperty("screens", out var scs) && scs.ValueKind == JsonValueKind.Array
                        ? scs.EnumerateArray().Take(16).Select(x => ((int)Num(x, "n"), Bool(x, "on"))).ToList() : [];
                    SessionsChanged?.Invoke();
                    break;
                // A link or text shared from the phone: onto this PC's clipboard.
                case "text": TextFromPhone?.Invoke(s.DeviceName, Truncate(Str(msg, "text"), 100_000)); break;
                case "fchunk": await Transfers.OnChunkAsync(s, msg); break;
                case "fend": await Transfers.OnEndAsync(s, msg); break;
                case "clipsub": s.WantsClipboard = Bool(msg, "on"); break;
                case "audio":
                    s.Audio?.Dispose();
                    s.Audio = null;
                    if (Bool(msg, "on") && s.SupportsScreen)
                    {
                        try { s.Audio = new AudioStreamer(s); }
                        catch (Exception ex) { Log.Write($"Sound: couldn't capture ({ex.Message})"); }
                    }
                    break;
                case "clip" when s.WantsClipboard: ClipboardFromViewer?.Invoke(Truncate(Str(msg, "text"), 1_000_000)); break;
                case "pv" when !s.PhoneId.StartsWith("pc-"): await OnPhoneView(s, msg); break;
                case "pvctl" when s.PhoneView is { } pvc:
                    { bool on = Bool(msg, "on"); _ = pvc.Dispatcher.BeginInvoke(() => pvc.SetControl(on)); }
                    break;
                case "pvstate" when s.PhoneView is { } pvw:
                    { bool paused = Bool(msg, "paused"); string why = Truncate(Str(msg, "why"), 200); _ = pvw.Dispatcher.BeginInvoke(() => pvw.SetPaused(paused, why)); }
                    break;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[{s}] {type}: {ex}");
        }
    }

    // ------------------------------------------------------------------ auth

    private async Task OnHello(ClientSession s, JsonElement msg)
    {
        if (s.Secure != null) return; // one handshake per connection
        string epk = Str(msg, "epk");
        if (epk.Length == 0)
        {
            await s.SendJsonAsync(new
            {
                t = "denied",
                code = "update",
                reason = "Update PC Remote on your phone: this PC now uses an encrypted connection. Scan \"Get the app\" in PC Remote on the PC.",
            });
            s.Close();
            return;
        }

        SecureChannel channel; string pcEpk, idk, hsig;
        try { (channel, pcEpk, idk, hsig) = SecureChannel.AcceptPhone(epk); }
        catch { s.Close(); return; }

        s.Nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        await s.SendJsonAsync(new
        {
            t = "challenge",
            v = ProtocolVersion,
            name = Settings.PcName,
            id = Settings.DeviceId,
            pw = Settings.HasPassword,
            nonce = s.Nonce,
            epk = pcEpk,
            idk,
            hsig,
        });
        s.Secure = channel; // everything after the challenge is sealed
    }

    /// <summary>
    /// 1.5.0: a PC signs its id and this connection's nonce with its identity key ("pidk", "pidsig"). Without that,
    /// a friend's id ("pc-" + its id, which isn't secret) was enough to be let in as that friend.
    /// </summary>
    private static void VerifyPc(ClientSession s, JsonElement msg)
    {
        try
        {
            string pidk = Str(msg, "pidk"), pidsig = Str(msg, "pidsig");
            if (pidk.Length == 0 || pidsig.Length == 0 || s.Nonce == null) return;
            byte[] spki = Convert.FromBase64String(pidk);
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(spki, out _);
            if (!key.VerifyData(Encoding.UTF8.GetBytes($"pcremote-pc|{s.PhoneId}|{s.Nonce}"), Convert.FromBase64String(pidsig),
                    HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) return;
            s.PcKey = Convert.ToHexString(SHA256.HashData(spki)).ToLowerInvariant();
            s.PcVerified = true;
        }
        catch { /* not verified */ }
    }

    /// <summary>The PC id without "pc-" and a further screen's "/n".</summary>
    public static string PcIdOf(string phoneId) => phoneId.StartsWith("pc-") ? phoneId[3..].Split('/')[0] : "";

    /// <summary>The security key this PC knows for a "pc-" id: a friend's card, or the key it had when trusted.</summary>
    private string? ExpectedPcKey(string phoneId)
    {
        string id = PcIdOf(phoneId);
        lock (Settings)
        {
            if (Settings.KnownPcs.FirstOrDefault(k => k.Id == id) is { Fingerprint.Length: > 0 } k) return k.Fingerprint;
            return Settings.KnownPhones.FirstOrDefault(p => p.PhoneId == "pc-" + id)?.PcKey is { Length: > 0 } pk ? pk : null;
        }
    }

    /// <summary>A PC whose identity is proven (friend-only actions need it).</summary>
    private static bool IsProvenPc(ClientSession s) => s.PhoneId.StartsWith("pc-") && s.PcVerified;

    private async Task OnAuth(ClientSession s, JsonElement msg)
    {
        s.AuthStarted = true;
        if (_guesses.TryGetValue(AddressKey(s), out var g) && g.Until > DateTime.UtcNow)
        {
            int min = Math.Max(1, (int)Math.Ceiling((g.Until - DateTime.UtcNow).TotalMinutes));
            await s.SendJsonAsync(new { t = "denied", code = "busy", reason = $"Too many wrong passwords. Try again in {min} minute{(min == 1 ? "" : "s")}." });
            s.Close();
            return;
        }
        s.DeviceName = Truncate(Str(msg, "dev", "Phone"), 40);
        s.PhoneId = Truncate(Str(msg, "pid"), 64);
        if (s.PhoneId.StartsWith("pc-"))
        {
            VerifyPc(s, msg);
            if (s.PcVerified && ExpectedPcKey(s.PhoneId) is { } expected && !string.Equals(expected, s.PcKey, StringComparison.OrdinalIgnoreCase))
            {
                Log.Write($"{s.DeviceName} ({s.Address}) refused: it uses the id of a PC known here, with another security key");
                await Task.Delay(1500);
                await s.SendJsonAsync(new { t = "denied", code = "key", reason = $"This PC's security key doesn't match the one {Settings.PcName} knows for it." });
                s.Close();
                return;
            }
        }
        if (msg.TryGetProperty("req", out var req) && req.ValueKind == JsonValueKind.Object && s.PcVerified && s.CompanionOf == null)
            s.Request = req.Clone();
        s.CanReceiveFiles = msg.TryGetProperty("recv", out var recv) && recv.ValueKind == JsonValueKind.Array
                            && recv.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == "files");
        s.LinkMtu = (int)Num(msg, "mtu");
        string token = Str(msg, "tk");
        string mac = Str(msg, "mac");

        bool ok = !Settings.HasPassword
                  || (token.Length > 0 && FixedEquals(token, PairToken))
                  || (s.Nonce != null && mac.Length > 0 && FixedEquals(mac, ExpectedMac(s.Nonce)))
                  || (s.PcVerified && ExpectedPeer(s)); // a PC this PC asked to connect back

        if (s.IsRemote)
        {
            // Over the internet the phone must also prove it has the link key from the QR code.
            string proof = Str(msg, "rk");
            bool keyOk = Remote.Enabled && s.Nonce != null && proof.Length > 0 && FixedEquals(proof, Remote.ExpectedProof(s.Nonce));
            if (!keyOk)
            {
                Log.Write($"Internet connection from {s.Address} refused: no valid link key");
                await Task.Delay(1500);
                await s.SendJsonAsync(new { t = "denied", code = "remote", reason = "This PC doesn't allow this phone over the internet. Scan the Connect code in PC Remote on the PC again." });
                s.Close();
                return;
            }
        }

        if (!ok)
        {
            var key = AddressKey(s);
            var now = _guesses.AddOrUpdate(key, (1, DateTime.MinValue), (_, v) => (v.Fails + 1, v.Until));
            if (now.Fails % 5 == 0)
            {
                var wait = TimeSpan.FromMinutes(Math.Min(60, 5 << Math.Min(4, now.Fails / 5 - 1)));
                _guesses[key] = (now.Fails, DateTime.UtcNow + wait);
                Log.Write($"{now.Fails} wrong passwords from {key}: it waits {wait.TotalMinutes:0} minutes");
            }
            s.FailedAttempts++;
            await Task.Delay(Math.Min(5000, 400 * s.FailedAttempts)); // slow down guessing
            await s.SendJsonAsync(new { t = "denied", code = "password", reason = "Wrong password" });
            if (s.FailedAttempts >= 5) s.Close();
            return;
        }

        _guesses.TryRemove(AddressKey(s), out _);

        // A further screen of a PC that shows this PC's screens: it signed in like any device (password, link key),
        // and its secret ties it to that PC's main connection, so it's neither asked about nor counted.
        if (Str(msg, "ct") is { Length: > 0 } ct)
        {
            var main = Sessions.FirstOrDefault(x => x.CompanionToken != null && FixedEquals(ct, x.CompanionToken));
            if (main == null || !s.PhoneId.StartsWith(main.PhoneId + "/"))
            {
                await s.SendJsonAsync(new { t = "denied", code = "remote", reason = "The main connection for these screens has ended." });
                s.Close();
                return;
            }
            s.CompanionOf = main;
        }
        else if (s.Request is { } rq && Str(rq, "mode") is "friend" or "use")
        {
            await AnswerRequestOnlyAsync(s, rq);
            return;
        }
        else
        {
        // Device limit reached (Settings › Devices connected at the same time):
        //  - a device the PC asks about: the question says who gets disconnected (the one connected longest), and
        //    Allow disconnects it; Don't allow leaves everyone as they are;
        //  - a device that isn't asked about (★ trusted, My phone, allowed in the last 10 minutes): refused as busy,
        //    unless "take over when idle" finds an idle one. Nobody chose to drop anyone.
        bool asks = NeedsAsking(s);
        var (others, samePhone) = OthersThan(s);
        bool full = Settings.MaxPhones > 0 && others.Count >= Settings.MaxPhones;
        if (full && !asks && await RefuseIfBusyAsync(s)) return;
        s.Replaces = full && asks ? Oldest(others)?.DeviceName : null;

        if (await DeviceAllowedAsync(s) is { } refused)
        {
            await s.SendJsonAsync(new { t = "denied", code = "remote", reason = refused });
            s.Close();
            return;
        }

        // The same phone reconnecting (or switching between Wi-Fi and Bluetooth) replaces its old connection.
        // Recounted: devices may have come or gone while the person at the PC was deciding.
        (others, samePhone) = OthersThan(s);
        while (Settings.MaxPhones > 0 && others.Count >= Settings.MaxPhones)
        {
            var drop = asks ? Oldest(others) : Settings.TakeOverIdle ? MostIdle(others) : null;
            if (drop == null)
            {
                await RefuseIfBusyAsync(s);
                s.Close();
                return;
            }
            await drop.SendJsonAsync(new
            {
                t = "kicked",
                reason = asks
                    ? $"Disconnected: someone at {Settings.PcName} let {s.DeviceName} connect instead."
                    : $"{s.DeviceName} took over, because this device hadn't been used for {AppSettings.IdleTakeoverMinutes} minutes.",
            });
            Log.Write($"{drop.DeviceName} disconnected to make room for {s.DeviceName}");
            drop.Close();
            others.Remove(drop);
        }

        foreach (var old in samePhone)
        {
            await old.SendJsonAsync(new { t = "kicked", reason = "This device connected again on another link." });
            old.Close();
        }
        }

        s.Authenticated = true;
        Unlock.Seen(s);
        var mon = Displays.Primary();
        await s.SendJsonAsync(new
        {
            t = "welcome",
            ver = UpdateCheck.Current.ToString(3), // shown in the phone's Settings (1.7.13)
            name = Settings.PcName,
            id = Settings.DeviceId,
            screen = Settings.AllowScreenView && s.SupportsScreen,
            extra = Settings.AllowExtraScreen && s.SupportsScreen,
            slow = s.IsSlowLink,
            link = s.Transport,
            you = s.Address, // how this PC sees the phone (Bluetooth address / IP)
            locked = Locked,
            lockInput = Locked && Unlock.LockInputActive,
            unlock = s.IsRemote ? "off" : await Unlock.PhoneStatusAsync(s.PhoneId), // off / untrusted / pending / ready
            remote = s.IsRemote,
            monitors = MonitorList(),
            keys = new[] { "numpad", "settings", "files", "text" }, // number-pad key names; Settings pages; files and links from the phone
            numLock = NumLockOn,
            rk = LinkKeyFor(s.PhoneId), // My phone / trusted: messages from this PC and connecting from anywhere
            w = mon.Width,
            h = mon.Height,
            card = s.SendFriendCard ? Friends.MyCard(Settings, Remote.Enabled) : null, // accepted "also be friends" (1.5.0)
        });
        SessionsChanged?.Invoke();
    }

    // ---------------------------------------------------------- held keys (PC viewers)

    private static readonly HashSet<ushort> Modifiers = [0x10, 0x11, 0x12, 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C];

    private void HoldKey(ClientSession s, ushort vk, bool ext, bool down)
    {
        lock (s.HeldKeys) { if (down) s.HeldKeys.Add((vk, ext)); else s.HeldKeys.Remove((vk, ext)); }
        Input.KeyStateVk(vk, down, ext);
    }

    /// <summary>Lets go of every key [s] still holds (it disconnected).</summary>
    private void ReleaseHeldKeys(ClientSession s)
    {
        List<(ushort Vk, bool Ext)> held;
        lock (s.HeldKeys) { held = [.. s.HeldKeys]; s.HeldKeys.Clear(); }
        foreach (var (vk, ext) in held) Input.KeyStateVk(vk, false, ext);
        if (held.Count > 0) Log.Write($"Released {held.Count} key(s) {s.DeviceName} still held when it left");
    }

    /// <summary>
    /// A viewer's click says which modifier keys are really down on its keyboard ("mods": virtual-key codes). Any
    /// modifier it holds here that isn't in that list lost its key-up on the way (Alt stuck = double-click opens
    /// Properties): let go of it before the click.
    /// </summary>
    private void ReleaseStrayModifiers(ClientSession s, JsonElement mods)
    {
        if (mods.ValueKind != JsonValueKind.Array) return;
        var down = mods.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Number).Select(x => (ushort)x.GetInt32()).ToHashSet();
        List<(ushort Vk, bool Ext)> stray;
        lock (s.HeldKeys)
        {
            stray = s.HeldKeys.Where(k => Modifiers.Contains(k.Vk) && !down.Contains(k.Vk)).ToList();
            foreach (var k in stray) s.HeldKeys.Remove(k);
        }
        foreach (var (vk, ext) in stray) Input.KeyStateVk(vk, false, ext);
        if (stray.Count > 0) Log.Write($"Released {stray.Count} modifier key(s) {s.DeviceName} had left held");
    }

    /// <summary>False for devices let in without asking: ★ trusted, My phone, connected right now on another link, or
    /// allowed in the last <see cref="ReconnectGrace"/>.</summary>
    private bool NeedsAsking(ClientSession s)
    {
        bool hasId = s.PhoneId.Length > 0;
        // 1.5.0: a PC that didn't prove its identity is asked about, whatever its id (and isn't a friend).
        if (s.PhoneId.StartsWith("pc-") && !s.PcVerified) return true;
        if (s.PcVerified && ExpectedPeer(s)) return false; // a PC this PC asked to connect back (Use its screens)
        KnownPhone? known;
        lock (Settings) known = hasId ? Settings.KnownPhones.FirstOrDefault(p => p.PhoneId == s.PhoneId) : null;
        if (known is { RemoteAllowed: true } or { MyPhone: true }) return false;
        if (hasId && Sessions.Any(x => x != s && x.PhoneId == s.PhoneId)) return false; // connected right now (switching link)
        if (hasId && _allowedRecently.TryGetValue(s.PhoneId, out var at) && DateTime.UtcNow - at < ReconnectGrace) return false;
        return true;
    }

    /// <summary>The device connected longest (the one Allow disconnects when the limit is reached).</summary>
    private static ClientSession? Oldest(IEnumerable<ClientSession> sessions) => sessions.OrderBy(x => x.ConnectedAt).FirstOrDefault();

    /// <summary>Connected devices other than [s], and [s]'s own older connections (the same phone on another link).</summary>
    private (List<ClientSession> Others, List<ClientSession> SamePhone) OthersThan(ClientSession s)
    {
        var others = Sessions.Where(x => x != s && x.CompanionOf == null).ToList(); // further screens aren't devices
        var same = s.PhoneId.Length > 0 ? others.Where(x => x.PhoneId == s.PhoneId).ToList() : [];
        return (others.Except(same).ToList(), same);
    }

    /// <summary>Refuses [s] when the device limit is reached and no connected device is idle enough to take over from.</summary>
    private async Task<bool> RefuseIfBusyAsync(ClientSession s)
    {
        var (others, _) = OthersThan(s);
        if (Settings.MaxPhones <= 0 || others.Count < Settings.MaxPhones) return false;
        if (Settings.TakeOverIdle && MostIdle(others) != null) return false;
        string who = others.Count == 1 ? others[0].DeviceName : $"{others.Count} devices";
        await s.SendJsonAsync(new
        {
            t = "denied",
            code = "busy",
            reason = $"{Settings.PcName} is already being controlled by {who}. Ask them to disconnect, or disconnect them in PC Remote on the PC.",
        });
        s.Close();
        return true;
    }

    /// <summary>
    /// The phone that has gone longest without input, if that's at least the idle limit. Phones showing the
    /// screen or acting as an extra screen are in use even without input.
    /// </summary>
    private ClientSession? MostIdle(IEnumerable<ClientSession> sessions) =>
        sessions
            .Where(x => DateTime.Now - x.LastActivity >= TimeSpan.FromMinutes(AppSettings.IdleTakeoverMinutes))
            .Where(x => x.StreamCts is not { IsCancellationRequested: false } && Extra.MonitorFor(x) == null)
            .OrderBy(x => x.LastActivity)
            .FirstOrDefault();

    /// <summary>Asks the person at the PC about a device that isn't ★ trusted or My phone (tests answer it with
    /// PCREMOTE_TEST_APPROVE=yes|trust|no). Null if nobody is asking.</summary>
    public Func<ClientSession, Task<Approval>>? ApproveDevice { get; set; }

    /// <summary>A device allowed "this time" may reconnect without asking for this long after it was last connected
    /// (Wi-Fi drops, switching between Wi-Fi and Bluetooth, coming back to the app).</summary>
    public static readonly TimeSpan ReconnectGrace = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, DateTime> _allowedRecently = new();
    private int _testAsked;

    /// <summary>Forgets a device's "this time" permission (Who connected › Remove).</summary>
    public void ForgetRecent(string phoneId) => _allowedRecently.TryRemove(phoneId, out _);

    /// <summary>
    /// Every device that isn't ★ trusted or My phone is asked about on the PC, on every route (Wi-Fi, Bluetooth,
    /// internet), unless it was allowed in the last <see cref="ReconnectGrace"/>. Returns why it's refused, or null.
    /// </summary>
    private async Task<string?> DeviceAllowedAsync(ClientSession s)
    {
        bool hasId = s.PhoneId.Length > 0;
        if (!NeedsAsking(s)) return null;

        string route = s.IsRemote ? "over the internet" : s.Transport == "Bluetooth" ? "over Bluetooth" : "on this network";
        string? testAnswer = TestSwitch("PCREMOTE_TEST_APPROVE") ?? (s.IsRemote ? TestSwitch("PCREMOTE_TEST_REMOTE_APPROVE") : null);
        Approval answer;
        if (s.Request is { } rq && testAnswer == null)
        {
            // A PC that isn't a friend asks to control this PC / to be its screens (1.5.0): one question, with
            // "also be friends".
            if (Locked) return $"{Settings.PcName} is locked. Only trusted devices and My phone can connect while it's locked.";
            var ans = await AskRequestAsync(s, rq);
            if (!IsConnected(s)) return "It left before the answer.";
            if (!ans.Ok) return $"Not accepted on {Settings.PcName}.";
            if (ans.Friend) SaveFriendFromRequest(s, rq);
            answer = ans.Friend ? Approval.Trust : Approval.Once;
        }
        else if (testAnswer != null)
        {
            await s.SendJsonAsync(new { t = "asking", replaces = s.Replaces });
            // "first": yes to the first question only (checks the 10-minute reconnect).
            answer = testAnswer switch
            {
                "trust" => Approval.Trust,
                "yes" => Approval.Once,
                "first" => Interlocked.Exchange(ref _testAsked, 1) == 0 ? Approval.Once : Approval.No,
                _ => Approval.No,
            };
        }
        else
        {
            if (Locked) return $"{Settings.PcName} is locked. Only trusted devices and My phone can connect while it's locked.";
            if (ApproveDevice == null) return "The PC didn't allow this device.";
            string from = AddressKey(s);
            if (_refusedUntil.TryGetValue(from, out var until) && until > DateTime.UtcNow)
                return $"Not allowed. Someone at {Settings.PcName} said no a moment ago; try again in a few minutes.";
            if (!_askingFrom.TryAdd(from, 0))
                return $"Someone at {Settings.PcName} is already being asked about a device from there. Wait for that answer.";
            try
            {
            Log.Write($"Asking on the PC whether {s.DeviceName} ({s.Address}, {route}) may connect");
            await s.SendJsonAsync(new { t = "asking", replaces = s.Replaces }); // the phone waits longer and says so
            bool unanswered = false;
            try { answer = await ApproveDevice(s).WaitAsync(TimeSpan.FromSeconds(ApprovalWindow.Seconds + 5)); }
            catch (TimeoutException) { answer = Approval.No; unanswered = true; }
            if (answer == Approval.No && !unanswered && IsConnected(s)) _refusedUntil[from] = DateTime.UtcNow.AddMinutes(3);
            }
            finally { _askingFrom.TryRemove(from, out _); }
            // 1.5.0: allowed after the device gave up: nobody is disconnected for it, and it isn't trusted.
            if (!IsConnected(s)) return "It left before the answer.";
        }
        if (answer == Approval.No) return $"Not allowed. Someone at {Settings.PcName} has to allow this device (or trust it in PC Remote › Home › Connected).";
        if (hasId) _allowedRecently[s.PhoneId] = DateTime.UtcNow;
        if (answer == Approval.Trust && hasId)
        {
            lock (Settings)
            {
                var p = Settings.KnownPhones.FirstOrDefault(x => x.PhoneId == s.PhoneId);
                if (p == null) Settings.KnownPhones.Insert(0, p = new KnownPhone { PhoneId = s.PhoneId, Name = s.DeviceName, LastSeen = DateTime.Now });
                p.RemoteAllowed = true;
                if (s.PcVerified) p.PcKey = s.PcKey;
                Settings.Save();
            }
        }
        return null;
    }

    /// <summary>Test answers (PCREMOTE_TEST_*): only for a test copy with its own data folder, never the real app
    /// (1.5.0: before, setting the variable made any PC Remote allow every device).</summary>
    public static string? TestSwitch(string name) => AppSettings.IsTestData ? Environment.GetEnvironmentVariable(name) : null;

    /// <summary>Still connected (not closed while the person at the PC was deciding).</summary>
    public bool IsConnected(ClientSession s) => _sessions.ContainsKey(s.Id);

    // ---------------------------------------------------------- requests from PCs that aren't friends (1.5.0)

    /// <summary>The answer to a PC's request: accepted, also friends, and what to do after answering it.</summary>
    public sealed record RequestAnswer(bool Ok, bool Friend, Action? Then = null);

    /// <summary>Asks the person at this PC about a request ({mode: friend | use | control | give}).</summary>
    public Func<ClientSession, string, Task<RequestAnswer>>? ApproveRequest { get; set; }

    private async Task<RequestAnswer> AskRequestAsync(ClientSession s, JsonElement rq)
    {
        if (ApproveRequest == null) return new(false, false);
        string mode = Str(rq, "mode");
        if (TestSwitch("PCREMOTE_TEST_REQUEST") is { } test) return new(test != "no", test == "friend");
        Log.Write($"{s.DeviceName} ({s.Address}) asks: {mode}");
        await s.SendJsonAsync(new { t = "asking" });
        try { return await ApproveRequest(s, mode).WaitAsync(TimeSpan.FromSeconds(ApprovalWindow.Seconds + 5)); }
        catch (TimeoutException) { return new(false, false); }
    }

    /// <summary>The requesting PC's card ({id, n, fp, h, p, rk}), if it's that PC's own.</summary>
    private static JsonElement? CardOf(ClientSession s, JsonElement rq) =>
        rq.TryGetProperty("card", out var card) && card.ValueKind == JsonValueKind.Object
        && Friends.IdOf(card) == PcIdOf(s.PhoneId) && string.Equals(Str(card, "fp"), s.PcKey, StringComparison.OrdinalIgnoreCase)
            ? card : null;

    private void SaveFriendFromRequest(ClientSession s, JsonElement rq)
    {
        if (CardOf(s, rq) is not { } card) return;
        Friends.Save(Settings, card, s.IsRemote ? null : s.Address);
        s.SendFriendCard = true;
        FriendsChanged?.Invoke();
    }

    /// <summary>
    /// A request that needs no session here: "friend" (just be friends) and "use" (the other PC wants this PC's
    /// monitors: this PC connects to it). Answered, then the connection ends.
    /// </summary>
    private async Task AnswerRequestOnlyAsync(ClientSession s, JsonElement rq)
    {
        var card = CardOf(s, rq);
        var ans = card == null ? new RequestAnswer(false, false) : await AskRequestAsync(s, rq);
        if (!IsConnected(s)) return;
        if (ans.Ok && ans.Friend) SaveFriendFromRequest(s, rq);
        // Its card (with the internet key) only goes to a friend.
        var reply = ans.Ok && ans.Friend ? Friends.MyCard(Settings, Remote.Enabled) : new Dictionary<string, object?>();
        reply["t"] = "request";
        reply["ok"] = ans.Ok;
        reply["friend"] = ans.Ok && ans.Friend;
        if (!ans.Ok) reply["reason"] = card == null ? "That PC's card doesn't match." : $"Not accepted on {Settings.PcName}.";
        await s.SendJsonAsync(reply);
        await Task.Delay(300);
        s.Close();
        if (ans.Ok) ans.Then?.Invoke();
    }

    // A PC this PC asked to connect back (it accepted "Use its screens"): let in without asking or a password,
    // once its identity key proves it's that PC.
    private readonly ConcurrentDictionary<string, (string Key, DateTime Until)> _expected = new();

    public void ExpectPeer(string pcId, string key, TimeSpan within) => _expected[pcId] = (key.ToLowerInvariant(), DateTime.UtcNow + within);

    private bool ExpectedPeer(ClientSession s) =>
        _expected.TryGetValue(PcIdOf(s.PhoneId), out var e) && e.Until > DateTime.UtcNow && string.Equals(e.Key, s.PcKey, StringComparison.OrdinalIgnoreCase);

    private string ExpectedMac(string nonce)
    {
        using var h = new HMACSHA256(Convert.FromHexString(Settings.PasswordKey));
        return Convert.ToHexString(h.ComputeHash(Encoding.UTF8.GetBytes(nonce))).ToLowerInvariant();
    }

    private static bool FixedEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a.ToLowerInvariant()), Encoding.UTF8.GetBytes(b.ToLowerInvariant()));

    private object MonitorList() => Displays.GetMonitors().Select(m => new
    {
        i = m.Index,
        dev = m.DeviceName,
        w = m.Width,
        h = m.Height,
        primary = m.Primary,
        phone = Extra.IsPhoneScreen(m.DeviceName),
    });

    // ---------------------------------------------------------- screen view

    private void OnAbsolute(ClientSession s, JsonElement msg)
    {
        var mon = ScreenCapture.GetMonitor(s.StreamDevice);
        double x = Math.Clamp(Num(msg, "x"), 0, 1), y = Math.Clamp(Num(msg, "y"), 0, 1);
        Input.MoveAbsolute(mon.X + (int)Math.Round(x * (mon.Width - 1)), mon.Y + (int)Math.Round(y * (mon.Height - 1)));
    }

    private async Task OnScreen(ClientSession s, JsonElement msg)
    {
        s.StreamCts?.Cancel();
        s.StreamCts = null;

        bool on = Bool(msg, "on");
        if (!on) return;

        bool wantsExtra = Bool(msg, "xs");
        if (!s.SupportsScreen || (!wantsExtra && !Settings.AllowScreenView))
        {
            await s.SendJsonAsync(new { t = "scr", on = false, reason = "Screen view is turned off on this PC" });
            return;
        }

        if (s.IsSlowLink) Log.Write($"Screen requested over {s.Transport} by {s.DeviceName} (extra={wantsExtra})");
        if (s.ScreenUnavailableReason is { } why)
        {
            Log.Write($"Screen refused: {why}");
            await s.SendJsonAsync(new { t = "scr", on = false, reason = why });
            return;
        }

        MonitorInfo mon;
        if (wantsExtra)
        {
            var extra = Extra.MonitorFor(s);
            if (extra == null)
            {
                await s.SendJsonAsync(new { t = "scr", on = false, reason = "The extra screen isn't on" });
                return;
            }
            mon = extra;
        }
        else
        {
            mon = ScreenCapture.GetMonitor(Str(msg, "dev") is { Length: > 0 } d ? d : null, (int)Num(msg, "mon", -1));
        }
        s.StreamDevice = mon.DeviceName;

        int maxW = Math.Clamp((int)Num(msg, "w", 1280), 320, 3840);
        int q = Math.Clamp((int)Num(msg, "q", 60), 10, 95);
        int fps = Math.Clamp((int)Num(msg, "fps", 15), 1, 30);
        if (s.IsSlowLink)
        {
            // Bluetooth LE moves ~20–60 KB/s: small, soft frames (~8–15 KB) keep it usable at a few frames per second.
            maxW = Math.Min(maxW, 640);
            q = Math.Min(q, 30);
            fps = Math.Min(fps, 4);
        }

        // H.264 video when the phone can show it and the link is fast enough (not Bluetooth).
        bool video = !s.IsSlowLink && StrArray(msg, "vc").Contains("h264") && Settings.VideoStreaming;
        int vfps = Math.Clamp((int)Num(msg, "vfps", 30), 5, 60);
        await s.SendJsonAsync(new { t = "scr", on = true, mon = mon.Index, dev = mon.DeviceName, xs = wantsExtra, w = mon.Width, h = mon.Height, codec = video ? "h264" : "jpeg" });

        var cts = new CancellationTokenSource();
        s.StreamCts = cts;
        s.StreamIsExtra = wantsExtra;
        s.StreamIsVideo = video;
        s.StreamDrawsPointer = !msg.TryGetProperty("ptr", out var ptr) || ptr.ValueKind != JsonValueKind.False;
        while (s.FrameAck.CurrentCount > 0) s.FrameAck.Wait(0);
        s.FrameAck.Release(s.PicturesInFlight);
        s.VideoWindow = Bool(msg, "lowlat") ? 2 : Video.VideoStreamer.MaxInFlight;
        while (s.VideoCredits.CurrentCount > s.VideoWindow) s.VideoCredits.Wait(0);
        while (s.VideoCredits.CurrentCount < s.VideoWindow) s.VideoCredits.Release();
        if (!video)
        {
            _ = Task.Run(() => StreamLoop(s, mon.DeviceName, wantsExtra, maxW, q, fps, cts.Token));
            return;
        }
        // Video blocks on the encoder and the screen: its own thread.
        _ = Task.Factory.StartNew(async () =>
        {
            if (Video.VideoStreamer.Run(s, mon.DeviceName, wantsExtra, maxW, q, vfps, cts.Token) || cts.IsCancellationRequested) return;
            // Couldn't start video on this PC: fall back to pictures.
            s.StreamIsVideo = false;
            await s.SendJsonAsync(new { t = "scr", on = true, mon = mon.Index, dev = mon.DeviceName, xs = wantsExtra, w = mon.Width, h = mon.Height, codec = "jpeg" });
            await StreamLoop(s, mon.DeviceName, wantsExtra, maxW, q, fps, cts.Token);
        }, cts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private static async Task StreamLoop(ClientSession s, string device, bool extra, int maxW, int quality, int fps, CancellationToken ct)
    {
        var minInterval = TimeSpan.FromMilliseconds(1000.0 / fps);
        var sw = new Stopwatch();
        int lastW = 0, lastH = 0;
        // Bluetooth: send only the parts of the screen that changed (whole picture now and then).
        var diff = s.IsSlowLink ? new TileDiff() : null;
        var lastFull = DateTime.MinValue;
        bool awaitingAck = true; // the first wait passes immediately (OnScreen released it)
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Wait until the phone has displayed the previous frame (no buffering lag on slow Wi-Fi).
                if (awaitingAck)
                {
                    bool acked = await s.FrameAck.WaitAsync(TimeSpan.FromSeconds(2), ct);
                    if (!acked && s.IsSlowLink) { Log.Write("BLE frame: phone didn't confirm the previous picture within 2 s"); diff?.Reset(); }
                }
                // On Bluetooth, pointer moves go first: hold pictures while a finger moves (touchpad or a drag on
                // the screen picture). A tap / release sends a fresh picture right away (NudgePicture).
                for (int i = 0; s.IsSlowLink && i < 20 && DateTime.Now - s.LastTouchpadMove < TimeSpan.FromMilliseconds(350); i++)
                    await Task.Delay(100, ct);
                sw.Restart();

                var mon = Displays.Find(device);
                if (mon == null)
                {
                    await s.SendJsonAsync(new { t = "scr", on = false, reason = "That screen was disconnected" });
                    return;
                }
                if (lastW != 0 && (mon.Width != lastW || mon.Height != lastH))
                    await s.SendJsonAsync(new { t = "scr", on = true, mon = mon.Index, dev = mon.DeviceName, xs = extra, w = mon.Width, h = mon.Height });
                lastW = mon.Width; lastH = mon.Height;

                if (diff == null)
                {
                    await s.SendBinaryAsync(ScreenCapture.CaptureJpeg(mon, maxW, quality));
                    awaitingAck = true;
                }
                else
                {
                    using var bmp = ScreenCapture.Capture(mon, maxW);
                    if (DateTime.Now - lastFull > TimeSpan.FromSeconds(30)) diff.Reset(); // occasional full refresh
                    var rects = diff.Changed(bmp);
                    if (rects == null)
                    {
                        await s.SendBinaryAsync(ScreenCapture.EncodeJpeg(bmp, quality));
                        lastFull = DateTime.Now;
                        awaitingAck = true;
                    }
                    else if (rects.Count > 0)
                    {
                        await s.SendBinaryAsync(TileDiff.PackTiles(bmp, rects, quality));
                        awaitingAck = true;
                    }
                    else
                    {
                        awaitingAck = false; // nothing changed: nothing to send, check again shortly
                    }
                }
                // Wait for the next picture slot, but go right away if the phone touched the picture.
                var left = minInterval - sw.Elapsed;
                if (left > TimeSpan.Zero) await s.PictureNudge.WaitAsync(left, ct);
                else while (s.PictureNudge.CurrentCount > 0) s.PictureNudge.Wait(0);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Write($"Screen stream stopped: {ex.Message}"); }
    }

    // --------------------------------------------------------- extra screen

    private async Task OnExtraScreen(ClientSession s, JsonElement msg)
    {
        string phoneId = s.PhoneId.Length > 0 ? s.PhoneId : $"session-{s.Id}";

        if (!Bool(msg, "on"))
        {
            s.StreamCts?.Cancel();
            await Extra.DisableAsync(phoneId);
            await s.SendJsonAsync(new { t = "xs", on = false, monitors = MonitorList() });
            return;
        }

        if (!Settings.AllowExtraScreen || !s.SupportsScreen)
        {
            await s.SendJsonAsync(new { t = "xs", on = false, error = s.SupportsScreen ? "Extra screen is turned off on this PC." : "Extra screen isn't available on this connection." });
            return;
        }

        if (!VirtualDisplay.IsDriverInstalled())
            await s.SendJsonAsync(new { t = "xs", state = "approve", message = "Approve the one-time display driver install on your PC." });

        try
        {
            Log.Write($"Extra screen requested by {s.DeviceName} ({(int)Num(msg, "w")}x{(int)Num(msg, "h")})");
            var mon = await Extra.EnableAsync(s, phoneId, (int)Num(msg, "w"), (int)Num(msg, "h"));
            Log.Write($"Extra screen on: {mon.DeviceName} {mon.Width}x{mon.Height}");
            await s.SendJsonAsync(new { t = "xs", on = true, dev = mon.DeviceName, w = mon.Width, h = mon.Height, monitors = MonitorList() });
        }
        catch (Exception ex)
        {
            Log.Write($"Extra screen failed: {ex.Message}");
            await s.SendJsonAsync(new { t = "xs", on = false, error = ex.Message });
        }
    }

    private Task OnListWindows(ClientSession s)
    {
        var phoneDev = Extra.MonitorFor(s)?.DeviceName;
        var list = WindowMover.ListWindows().Select(w => new
        {
            h = w.Handle.ToString(),
            title = w.Title,
            app = w.App,
            here = phoneDev != null && string.Equals(w.MonitorDevice, phoneDev, StringComparison.OrdinalIgnoreCase),
        });
        return s.SendJsonAsync(new { t = "wins", list });
    }

    private async Task OnMoveWindow(ClientSession s, JsonElement msg)
    {
        if (!long.TryParse(Str(msg, "h"), out long handle)) return;
        var h = new IntPtr(handle);
        bool ok;
        string to = Str(msg, "to");
        if (to == "back") ok = WindowMover.SendBack(h);
        else if (to == "dev")
        {
            // From the phone screen (or anywhere) to a specific PC screen.
            var target = Displays.Find(Str(msg, "dev"));
            ok = target != null && WindowMover.MoveTo(h, target, rememberOrigin: false);
        }
        else
        {
            var mon = Extra.MonitorFor(s);
            ok = mon != null && WindowMover.MoveTo(h, mon);
        }
        await s.SendJsonAsync(new { t = "moved", ok, monitors = MonitorList() });
    }

    // ------------------------------------------------- Ctrl+Alt+Del actions

    /// <summary>
    /// What the Ctrl+Alt+Del screen offers, done directly — Windows never accepts Ctrl+Alt+Del from software.
    /// </summary>
    private async Task OnPower(ClientSession s, string action)
    {
        bool ok = action switch
        {
            "lock" => LockWorkStation(),
            "signout" => ExitWindowsEx(EWX_LOGOFF, SHTDN_REASON_FLAG_PLANNED),
            "taskmgr" => Input.PressKey("esc", ["ctrl", "shift"]),
            _ => false,
        };
        await s.SendJsonAsync(new { t = "power", @do = action, ok });
    }

    private const uint EWX_LOGOFF = 0, SHTDN_REASON_FLAG_PLANNED = 0x80000000;
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool LockWorkStation();
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool ExitWindowsEx(uint flags, uint reason);

    // ---------------------------------------------------------- JSON helpers

    private static string Str(JsonElement e, string name, string fallback = "") =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;

    private static double Num(JsonElement e, string name, double fallback = 0) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;

    private static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static List<string> StrArray(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : [];

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n];
}
