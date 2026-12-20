using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PcRemote.Services;

namespace PcRemote.Unlock;

/// <summary>
/// The "unlock with phone" brain, running as SYSTEM inside the PcRemoteUnlock service.
///   App pipe (\\.\pipe\PcRemoteUnlock.App): the PC Remote app in the user's session sets the password,
///     manages trusted phones, asks for challenges and forwards signed approvals from phones.
///   CP pipe  (\\.\pipe\PcRemoteUnlock.CP, SYSTEM only): the lock-screen tile (credential provider, inside
///     LogonUI) waits here; on a valid approval it receives the account to sign in with.
/// One JSON object per line in both directions on the app pipe.
/// </summary>
public sealed class UnlockServiceCore : IDisposable
{
    public const string AppPipeName = "PcRemoteUnlock.App";
    public const string CpPipeName = "PcRemoteUnlock.CP";
    // Long enough for the user to find the phone's fingerprint sensor.
    private static readonly TimeSpan ChallengeLifetime = TimeSpan.FromSeconds(60);

    private readonly string _storePath;
    private readonly bool _serviceMode;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private UnlockStore _store;
    private StreamWriter? _cp;                       // the waiting lock-screen tile, if any
    private readonly Dictionary<string, (string Nonce, DateTime Expires)> _challenges = new();
    private readonly Dictionary<string, Queue<DateTime>> _challengeTimes = new();

    public UnlockServiceCore(string storePath, bool serviceMode)
    {
        _storePath = storePath;
        _serviceMode = serviceMode;
        _store = UnlockStore.Load(storePath);
    }

    /// <summary>Set by the service from Windows session lock/unlock notifications.</summary>
    public bool Locked { get; set; }

    public void Start()
    {
        // Several listeners, so there's always a free pipe instance even while others are busy or closing.
        for (int i = 0; i < 3; i++) _ = Task.Run(() => AppPipeLoop(_cts.Token));
        _ = Task.Run(() => CpPipeLoop(_cts.Token));
        _ = Task.Run(() => HelperPipeLoop(_cts.Token));
    }

    public void Dispose() => _cts.Cancel();

    // ------------------------------------------------------------- app pipe

    private async Task AppPipeLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try { pipe = CreatePipe(AppPipeName, allowInteractiveUsers: true, maxInstances: 6); }
            catch (Exception ex) { Log.Write($"Unlock: can't create app pipe: {ex.Message}"); await Task.Delay(2000, ct); continue; }
            try { await pipe.WaitForConnectionAsync(ct); }
            catch { pipe.Dispose(); break; }
            await ServeApp(pipe, ct);
        }
    }

    private async Task ServeApp(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using var _ = pipe;
        SecurityIdentifier? caller = null;
        bool callerIsAdmin = false;

        using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
        bool inputStream = false;
        while (!ct.IsCancellationRequested && pipe.IsConnected)
        {
            string? line;
            try { line = await reader.ReadLineAsync(ct); } catch { break; }
            if (line == null) break;

            // After "input_stream", every line is a phone input command for the lock screen (no replies).
            if (inputStream) { ForwardInput(line); continue; }

            // Windows only lets us see who is calling after their first message has been read.
            if (caller == null)
            {
                try
                {
                    pipe.RunAsClient(() =>
                    {
                        using var id = WindowsIdentity.GetCurrent();
                        caller = id.User;
                        callerIsAdmin = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
                    });
                }
                catch { return; }
                if (caller == null) return;
            }
            JsonObject reply;
            try
            {
                var req = JsonNode.Parse(line)!.AsObject();
                reply = (string?)req["cmd"] == "approve" && _serviceMode
                    ? await ApproveWakingAsync(req, caller!)
                    : (string?)req["cmd"] == "lock_shot"
                    ? await LockShotAsync(req, caller!)
                    : Handle(req, caller!, callerIsAdmin);
            }
            catch (Exception ex) { reply = Fail($"Error: {ex.Message}"); }
            if (reply["stream"]?.GetValue<bool>() == true) inputStream = true;
            try { await writer.WriteLineAsync(reply.ToJsonString()); } catch { break; }
        }
    }

    /// <summary>One request from the PC Remote app. Exposed for tests.</summary>
    public JsonObject Handle(JsonObject req, SecurityIdentifier caller, bool callerIsAdmin)
    {
        string cmd = (string?)req["cmd"] ?? "";
        lock (_gate)
        {
            bool enrolled = _store.UserSid.Length > 0;
            bool isOwner = enrolled && _store.UserSid == caller.Value;

            if (cmd == "status")
            {
                return new JsonObject
                {
                    ["ok"] = true,
                    ["setUp"] = _store.HasPassword,
                    ["noPassword"] = _store.NoPassword,
                    ["user"] = enrolled ? $"{_store.Domain}\\{_store.UserName}" : null,
                    ["mine"] = !enrolled || isOwner,
                    ["locked"] = Locked,
                    ["lockScreenReady"] = _cp != null,
                    ["lockInput"] = _store.LockInputEnabled,
                    ["phones"] = new JsonArray(_store.Phones.Select(p => (JsonNode)new JsonObject { ["phoneId"] = p.PhoneId, ["name"] = p.Name }).ToArray()),
                };
            }

            if (cmd == "remove")
            {
                if (enrolled && !isOwner && !callerIsAdmin) return Fail("Only the person who set this up (or an administrator) can remove it.");
                UnlockStore.Delete(_storePath);
                _store = new UnlockStore();
                _challenges.Clear();
                return Ok();
            }

            // Console test mode only (never in the installed service): fake the lock state and enrollment.
            if (cmd == "debug_lock" && !_serviceMode) { Locked = (bool?)req["on"] == true; return Ok(); }
            if (cmd == "debug_enroll" && !_serviceMode)
            {
                var (u, d) = AccountOf(caller);
                _store.UserSid = caller.Value; _store.UserName = u; _store.Domain = d;
                _store.SetPassword((string?)req["password"] ?? "test-password");
                Save();
                return Ok();
            }

            if (cmd == "set_password")
            {
                if (enrolled && !isOwner) return Fail("Fingerprint unlock was set up by another Windows user on this PC.");
                bool noPassword = (bool?)req["noPassword"] == true;
                string password = noPassword ? "" : (string?)req["password"] ?? "";
                var (user, domain) = AccountOf(caller);
                if (noPassword ? !HasBlankPassword(user, domain) : !CheckPassword(user, domain, password))
                    return Fail(noPassword
                        ? "This Windows account has a password, so it's needed here. (A PIN won't work; use the account password.)"
                        : "That isn't the Windows password for this account. (A PIN won't work here; use the account password.)");
                _store.UserSid = caller.Value;
                _store.UserName = user;
                _store.Domain = domain;
                _store.NoPassword = noPassword;
                _store.SetPassword(password);
                Save();
                return Ok();
            }

            if (cmd == "set_lock_input")
            {
                if (enrolled && !isOwner) return Fail("PC Remote's lock-screen settings belong to another Windows user.");
                if (!enrolled)
                {
                    var (u, d) = AccountOf(caller);
                    _store.UserSid = caller.Value; _store.UserName = u; _store.Domain = d;
                }
                _store.LockInputEnabled = (bool?)req["on"] == true;
                Save();
                if (!_store.LockInputEnabled) StopHelper();
                return Ok();
            }

            // Everything below is only for the person who set it up.
            if (!isOwner) return Fail(enrolled ? "Fingerprint unlock belongs to another Windows user." : "Set your Windows password first.");

            switch (cmd)
            {
                case "trust":
                {
                    string phoneId = (string?)req["phoneId"] ?? "", name = (string?)req["name"] ?? "Phone", pub = (string?)req["pub"] ?? "";
                    if (phoneId.Length == 0) return Fail("Missing phone id.");
                    try { using var key = ECDsa.Create(); key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(pub), out _); }
                    catch { return Fail("The phone's key isn't valid."); }
                    _store.Phones.RemoveAll(p => p.PhoneId == phoneId);
                    _store.Phones.Add(new TrustedPhone { PhoneId = phoneId, Name = name, PublicKey = pub });
                    Save();
                    return Ok();
                }
                case "untrust":
                    _store.Phones.RemoveAll(p => p.PhoneId == (string?)req["phoneId"]);
                    _challenges.Remove((string?)req["phoneId"] ?? "");
                    Save();
                    return Ok();

                case "challenge":
                {
                    string phoneId = (string?)req["phoneId"] ?? "";
                    if (_store.Phones.All(p => p.PhoneId != phoneId)) return Fail("This phone isn't trusted for unlocking. Tick it in PC Remote on the PC.");
                    if (!_store.HasPassword) return Fail("Fingerprint unlock isn't set up on the PC.");
                    if (!RateOk(phoneId)) return Fail("Too many unlock attempts. Wait a minute.");
                    string nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                    _challenges[phoneId] = (nonce, DateTime.UtcNow + ChallengeLifetime);
                    return Ok(new JsonObject { ["nonce"] = nonce });
                }
                case "input_stream":
                    return Ok(new JsonObject { ["stream"] = true });

                case "approve":
                    return Approve((string?)req["phoneId"] ?? "", (string?)req["pcId"] ?? "", (string?)req["nonce"] ?? "", (string?)req["sig"] ?? "");
            }
            return Fail($"Unknown command '{cmd}'.");
        }
    }

    /// <summary>Message the phone signs: binds the signature to this PC and this one challenge.</summary>
    public static byte[] SignedPayload(string pcId, string nonce) => Encoding.UTF8.GetBytes($"pcremote-unlock|{pcId}|{nonce}");

    /// <summary>
    /// "approve" in the installed service. Windows only loads the PC Remote tile once the lock-screen curtain
    /// is lifted (a click or key press on the PC); until then there's nobody to hand the sign-in to. So if the
    /// tile isn't there yet, press Ctrl on the lock screen (through the lock-screen helper) and wait for it.
    /// </summary>
    private async Task<JsonObject> ApproveWakingAsync(JsonObject req, SecurityIdentifier caller)
    {
        string phoneId = (string?)req["phoneId"] ?? "", pcId = (string?)req["pcId"] ?? "",
               nonce = (string?)req["nonce"] ?? "", sig = (string?)req["sig"] ?? "";
        TrustedPhone phone;
        lock (_gate)
        {
            bool enrolled = _store.UserSid.Length > 0;
            if (!enrolled || _store.UserSid != caller.Value) return Fail(enrolled ? "Fingerprint unlock belongs to another Windows user." : "Set your Windows password first.");
            if (CheckApproval(phoneId, pcId, nonce, sig, out var p) is { } fail) return fail;
            phone = p!;
            if (!Locked) return Fail("The PC isn't locked.");
        }
        if (_cp == null)
        {
            Log.Write("Unlock: lock-screen tile not loaded yet; waking the lock screen");
            await WakeLockScreenAsync();
        }
        lock (_gate)
        {
            if (!Locked) return Fail("The PC isn't locked.");
            if (_cp == null) return Fail("The PC's lock screen didn't respond. Press a key on the PC once and try again.");
            return SendToTile(phone);
        }
    }

    private int _lockedSession = -1;

    private async Task WakeLockScreenAsync()
    {
        bool launchedHere = false;
        try
        {
            lock (_gate)
            {
                if (_helperProcess == IntPtr.Zero && _lockedSession >= 0)
                {
                    _helperProcess = LockScreenInput.Launch(_lockedSession);
                    launchedHere = _helperProcess != IntPtr.Zero;
                }
            }
            // Wait for the helper to connect, press Ctrl (lifts the curtain without typing anything), wait for the tile.
            bool pressed = false;
            for (int i = 0; i < 80 && _cp == null; i++) // up to 8 s
            {
                if (!pressed)
                {
                    lock (_gate)
                    {
                        if (_helper != null)
                        {
                            try { _helper.WriteLine("{\"t\":\"k\",\"k\":\"ctrl\"}"); pressed = true; }
                            catch { _helper = null; }
                        }
                    }
                }
                await Task.Delay(100);
            }
            if (!pressed) Log.Write("Unlock: couldn't reach the lock-screen helper to wake the lock screen");
        }
        finally
        {
            // Only keep the helper if the user wants phone control of the lock screen anyway.
            if (launchedHere && !_store.LockInputEnabled) StopHelper();
        }
    }

    private JsonObject Approve(string phoneId, string pcId, string nonce, string sig)
    {
        if (CheckApproval(phoneId, pcId, nonce, sig, out var phone) is { } fail) return fail;
        if (!Locked) return Fail("The PC isn't locked.");
        if (_cp == null) return Fail("The PC's lock screen isn't ready. Click or press a key on the PC once, or wait a moment and try again.");
        return SendToTile(phone!);
    }

    /// <summary>Checks the phone's signed answer to its challenge (uses the challenge up). Null = valid.</summary>
    private JsonObject? CheckApproval(string phoneId, string pcId, string nonce, string sig, out TrustedPhone? phone)
    {
        phone = null;
        var p = _store.Phones.FirstOrDefault(x => x.PhoneId == phoneId);
        if (p == null) return Fail("This phone isn't trusted for unlocking.");
        if (!_challenges.Remove(phoneId, out var ch) || ch.Nonce != nonce) return Fail("That unlock request isn't valid any more. Try again.");
        if (DateTime.UtcNow > ch.Expires) return Fail("The unlock request expired. Try again.");
        bool valid;
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(p.PublicKey), out _);
            valid = key.VerifyData(SignedPayload(pcId, nonce), Convert.FromBase64String(sig), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch { valid = false; }
        if (!valid)
        {
            Log.Write($"Unlock: bad signature from {p.Name}");
            return Fail("The phone's signature didn't check out.");
        }
        phone = p;
        return null;
    }

    private JsonObject SendToTile(TrustedPhone phone)
    {
        var cp = _cp!;
        string password;
        try { password = _store.GetPassword(); }
        catch { return Fail("The saved password can't be read. Enter it again in PC Remote on the PC."); }
        try
        {
            // Tab-separated; the tile clears it from memory after use.
            cp.WriteLine($"APPROVED\t{_store.UserName}\t{_store.Domain}\t{password}\t{phone.Name}");
        }
        catch
        {
            _cp = null;
            return Fail("The lock screen stopped listening. Try again.");
        }
        Log.Write($"Unlock: approved by {phone.Name}");
        return Ok();
    }

    private bool RateOk(string phoneId)
    {
        var q = _challengeTimes.TryGetValue(phoneId, out var existing) ? existing : _challengeTimes[phoneId] = new Queue<DateTime>();
        while (q.Count > 0 && DateTime.UtcNow - q.Peek() > TimeSpan.FromMinutes(1)) q.Dequeue();
        if (q.Count >= 5) return false;
        q.Enqueue(DateTime.UtcNow);
        return true;
    }

    private void Save() => _store.Save(_storePath, restrictAcl: _serviceMode);

    private static JsonObject Ok(JsonObject? extra = null)
    {
        var o = extra ?? new JsonObject();
        o["ok"] = true;
        return o;
    }

    private static JsonObject Fail(string reason) => new() { ["ok"] = false, ["reason"] = reason };

    private static (string User, string Domain) AccountOf(SecurityIdentifier sid)
    {
        var name = ((NTAccount)sid.Translate(typeof(NTAccount))).Value; // DOMAIN\user or PC\user
        int slash = name.IndexOf('\\');
        return slash < 0 ? (name, ".") : (name[(slash + 1)..], name[..slash]);
    }

    private static bool CheckPassword(string user, string domain, string password)
    {
        if (password.Length == 0) return false;
        if (!LogonUser(user, domain, password, LOGON32_LOGON_INTERACTIVE, LOGON32_PROVIDER_DEFAULT, out var token)) return false;
        CloseHandle(token);
        return true;
    }

    /// <summary>True when the account really has an empty password. Windows refuses a blank-password sign-in
    /// for anything but the console (error 1327, "account restriction") and says 1326 for a wrong password.</summary>
    private static bool HasBlankPassword(string user, string domain)
    {
        if (LogonUser(user, domain, "", LOGON32_LOGON_INTERACTIVE, LOGON32_PROVIDER_DEFAULT, out var token))
        {
            CloseHandle(token);
            return true;
        }
        return Marshal.GetLastWin32Error() == ErrorAccountRestriction;
    }

    private const int ErrorAccountRestriction = 1327;

    // ------------------------------------------------- lock-screen input helper

    private StreamWriter? _helper;     // connected helper on the lock-screen desktop
    private IntPtr _helperProcess;

    /// <summary>The PC locked: start the input helper on the lock screen (only if the user turned it on).</summary>
    public void OnLocked(int sessionId)
    {
        Locked = true;
        _lockedSession = sessionId;
        lock (_gate)
        {
            if (!_serviceMode || !_store.LockInputEnabled || _helperProcess != IntPtr.Zero) return;
            _helperProcess = LockScreenInput.Launch(sessionId);
        }
    }

    public void OnUnlocked()
    {
        Locked = false;
        StopHelper();
    }

    private void StopHelper()
    {
        IntPtr proc;
        lock (_gate)
        {
            try { _helper?.Dispose(); } catch { }
            _helper = null;
            proc = _helperProcess;
            _helperProcess = IntPtr.Zero;
        }
        if (proc != IntPtr.Zero) _ = Task.Run(() => LockScreenInput.Kill(proc)); // closing the pipe makes it exit
    }

    private readonly SemaphoreSlim _shotLock = new(1, 1);
    private TaskCompletionSource<string>? _shotWaiter;

    /// <summary>
    /// 1.5.2: a picture of the lock screen for a PC viewing this one (so it can sign in from there). Only for the
    /// person who set PC Remote's lock-screen control up, only while locked and that setting is on.
    /// </summary>
    private async Task<JsonObject> LockShotAsync(JsonObject req, SecurityIdentifier caller)
    {
        int I(string n, int d) { try { return (int?)req[n] ?? d; } catch { return d; } }
        string ask = JsonSerializer.Serialize(new { t = "shot", x = I("x", 0), y = I("y", 0), w = I("w", 1920), h = I("h", 1080), maxW = I("maxW", 1920), q = I("q", 70) });
        if (!await _shotLock.WaitAsync(3000)) return Fail("Busy.");
        try
        {
            var waiter = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                if (_store.UserSid.Length == 0 || _store.UserSid != caller.Value) return Fail("PC Remote's lock-screen settings belong to another Windows user.");
                if (!Locked) return Fail("The PC isn't locked.");
                if (!_store.LockInputEnabled) return Fail("Lock-screen control is off.");
                if (_helper == null) return Fail("The lock-screen helper isn't running.");
                _shotWaiter = waiter;
                try { _helper.WriteLine(ask); }
                catch { _helper = null; return Fail("The lock-screen helper went away."); }
            }
            var done = await Task.WhenAny(waiter.Task, Task.Delay(2500));
            lock (_gate) _shotWaiter = null;
            if (done != waiter.Task) return Fail("The lock-screen helper didn't answer.");
            var shot = JsonNode.Parse(waiter.Task.Result)!.AsObject();
            if (shot["ok"]?.GetValue<bool>() != true) return Fail((string?)shot["reason"] ?? "No picture.");
            return Ok(new JsonObject { ["jpg"] = (string?)shot["jpg"] });
        }
        catch (Exception ex) { return Fail(ex.Message); }
        finally { _shotLock.Release(); }
    }

    /// <summary>Passes one phone input command to the helper, only while locked and allowed.</summary>
    private void ForwardInput(string line)
    {
        lock (_gate)
        {
            if (!Locked || !_store.LockInputEnabled || _helper == null) return;
            try { _helper.WriteLine(line); }
            catch { _helper = null; }
        }
    }

    private async Task HelperPipeLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try { pipe = CreatePipe(LockScreenInput.PipeName, allowInteractiveUsers: !_serviceMode, maxInstances: 1); }
            catch (Exception ex) { Log.Write($"Unlock: can't create input pipe: {ex.Message}"); await Task.Delay(2000, ct); continue; }
            try { await pipe.WaitForConnectionAsync(ct); }
            catch { pipe.Dispose(); break; }

            var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096) { AutoFlush = true }; // disposing it (StopHelper) closes the pipe: the helper exits
            lock (_gate) _helper = writer;
            Log.Write("Unlock: lock-screen input helper connected");
            try
            {
                // The helper only answers picture requests (1.5.2); this returns when it goes away.
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, 65536, leaveOpen: true);
                string? line;
                while ((line = await reader.ReadLineAsync(ct)) != null)
                    lock (_gate) _shotWaiter?.TrySetResult(line);
            }
            catch { }
            lock (_gate) { if (_helper == writer) _helper = null; }
            pipe.Dispose();
        }
    }

    // --------------------------------------------------------------- CP pipe

    private async Task CpPipeLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try { pipe = CreatePipe(CpPipeName, allowInteractiveUsers: !_serviceMode, maxInstances: 1); }
            catch (Exception ex) { Log.Write($"Unlock: can't create lock-screen pipe: {ex.Message}"); await Task.Delay(2000, ct); continue; }
            try { await pipe.WaitForConnectionAsync(ct); }
            catch { pipe.Dispose(); break; }

            var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
            lock (_gate) _cp = writer;
            Log.Write("Unlock: lock-screen tile connected");
            try
            {
                // The tile only listens; reading returns 0 when it goes away (unlocked, LogonUI closed).
                var buf = new byte[64];
                while (await pipe.ReadAsync(buf, ct) > 0) { }
            }
            catch { }
            lock (_gate) { if (_cp == writer) _cp = null; }
            pipe.Dispose();
        }
    }

    private static NamedPipeServerStream CreatePipe(string name, bool allowInteractiveUsers, int maxInstances)
    {
        var sec = new PipeSecurity();
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        // Whoever runs the server (SYSTEM as a service; the user in console test mode) needs full control to
        // create more instances of the same pipe.
        using (var me = WindowsIdentity.GetCurrent())
            sec.AddAccessRule(new PipeAccessRule(me.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        if (allowInteractiveUsers)
        {
            // Signed-in users can talk to the app pipe; who may do what is checked per request.
            sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
            sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        }
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, maxInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 0, sec);
    }

    private const int LOGON32_LOGON_INTERACTIVE = 2, LOGON32_PROVIDER_DEFAULT = 0;

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LogonUser(string user, string domain, string password, int type, int provider, out IntPtr token);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
}
