using System.Text.Json.Nodes;
using PcRemote.Services;

namespace PcRemote.Unlock;

/// <summary>
/// The PC Remote app's side of "unlock with phone": remembers phones, handles the phone messages and talks
/// to the SYSTEM unlock service. Message formats are in docs/PROTOCOL.md ("Unlock").
/// </summary>
public sealed class UnlockFeature(AppSettings settings)
{
    /// <summary>Why this PC looks company-managed (null = personal). Checked once at startup.</summary>
    public string? ManagedReason { get; } =
        RemoteHost.TestSwitch("PCREMOTE_UNLOCK_TEST") == "1" ? null : ManagedPc.Reason(); // test switch (test copies only): see UnlockSetup.IsInstalled

    /// <summary>Blocked because the PC is company-managed and the user hasn't overridden it.</summary>
    public bool Blocked => ManagedReason != null && !settings.UnlockOverrideManaged;

    public event Action? Changed;

    public JsonObject? LastStatus { get; private set; }

    public async Task<JsonObject?> RefreshStatusAsync()
    {
        LastStatus = UnlockSetup.IsInstalled ? await UnlockClient.Command("status") : null;
        return LastStatus;
    }

    private static bool IsTrusted(JsonObject? status, string phoneId) =>
        status?["phones"] is JsonArray a && a.Any(p => (string?)p?["phoneId"] == phoneId);

    // ------------------------------------------------------------ phones

    /// <summary>Records a phone in the device history (called when it connects).</summary>
    public void Seen(ClientSession s)
    {
        if (s.PhoneId.Length == 0) return;
        lock (settings)
        {
            var p = settings.KnownPhones.FirstOrDefault(x => x.PhoneId == s.PhoneId);
            if (p == null) settings.KnownPhones.Insert(0, p = new KnownPhone { PhoneId = s.PhoneId });
            p.Name = s.DeviceName;
            p.LastSeen = DateTime.Now;
            p.LastLink = s.IsRemote ? "Internet" : s.Transport;
            if (settings.KnownPhones.Count > 30) settings.KnownPhones.RemoveRange(30, settings.KnownPhones.Count - 30);
            settings.Save();
        }
        Changed?.Invoke();
    }

    /// <summary>What this phone should show: off / untrusted / pending / ready.</summary>
    public async Task<string> PhoneStatusAsync(string phoneId)
    {
        if (Blocked || !UnlockSetup.IsInstalled) return "off";
        var st = await RefreshStatusAsync();
        if (st == null || st["setUp"]?.GetValue<bool>() != true) return "off";
        if (IsTrusted(st, phoneId)) return "ready";
        return settings.KnownPhones.Any(p => p.PhoneId == phoneId && p.UnlockKey != null) ? "pending" : "untrusted";
    }

    public async Task<object> EnrollAsync(ClientSession s, string pub)
    {
        if (Blocked) return new { t = "unlock_enroll", ok = false, reason = "Fingerprint unlock is blocked on this company-managed PC." };
        if (s.PhoneId.Length == 0 || pub.Length == 0) return new { t = "unlock_enroll", ok = false, reason = "Missing phone key." };
        try { Convert.FromBase64String(pub); } catch { return new { t = "unlock_enroll", ok = false, reason = "The phone's key isn't valid." }; }

        bool sameApprovedKey;
        KnownPhone phone;
        lock (settings)
        {
            var p = settings.KnownPhones.FirstOrDefault(x => x.PhoneId == s.PhoneId);
            if (p == null) settings.KnownPhones.Insert(0, p = new KnownPhone { PhoneId = s.PhoneId, Name = s.DeviceName, LastSeen = DateTime.Now });
            p.UnlockKey = pub;
            sameApprovedKey = p.TrustedKey == pub;
            if (!sameApprovedKey) p.TrustedKey = null;
            settings.Save();
            phone = p;
        }

        string status = await PhoneStatusAsync(s.PhoneId);
        // Ticked on the PC ahead of time: trust this key right away.
        if (phone.PreApproved && status != "off")
        {
            if (await TrustAsync(phone) == null)
            {
                Changed?.Invoke();
                return new { t = "unlock_enroll", ok = true, pending = false };
            }
            status = await PhoneStatusAsync(s.PhoneId);
        }
        if (status == "ready" && sameApprovedKey)
        {
            Changed?.Invoke();
            return new { t = "unlock_enroll", ok = true, pending = false };
        }
        // A new key (e.g. fingerprints changed on the phone): the earlier approval no longer counts.
        if (status == "ready") await UnlockClient.Command("untrust", ("phoneId", s.PhoneId));
        Changed?.Invoke();
        if (status == "off")
            return new { t = "unlock_enroll", ok = true, pending = true, reason = "Finish setting up \"Unlock with phone\" in PC Remote on the PC, then tick this phone." };
        // A re-enrolled key (e.g. fingerprints changed on the phone) must be approved again.
        return new { t = "unlock_enroll", ok = true, pending = true, reason = "Tick this phone under \"Unlock with phone\" in PC Remote on the PC." };
    }

    public async Task<object> ChallengeAsync(ClientSession s)
    {
        if (Blocked) return new { t = "unlock_challenge", error = "Fingerprint unlock is blocked on this company-managed PC." };
        if (!UnlockSetup.IsInstalled) return new { t = "unlock_challenge", error = "Fingerprint unlock isn't set up on this PC." };
        var r = await UnlockClient.Command("challenge", ("phoneId", s.PhoneId));
        if (r?["ok"]?.GetValue<bool>() != true)
            return new { t = "unlock_challenge", error = UnlockClient.Reason(r), code = IsUntrustedReason(r) ? "untrusted" : null };
        s.UnlockNonce = (string?)r["nonce"];
        return new { t = "unlock_challenge", nonce = s.UnlockNonce };
    }

    public async Task<object> UnlockAsync(ClientSession s, string sig, string pcId)
    {
        if (s.UnlockNonce is not { } nonce) return new { t = "unlock", ok = false, reason = "Ask for a new unlock first." };
        s.UnlockNonce = null;
        var r = await UnlockClient.CommandOnce("approve", 20000, ("phoneId", s.PhoneId), ("pcId", pcId), ("nonce", nonce), ("sig", sig));
        bool ok = r?["ok"]?.GetValue<bool>() == true;
        return ok
            ? new { t = "unlock", ok = true }
            : new { t = "unlock", ok = false, reason = UnlockClient.Reason(r), code = IsUntrustedReason(r) ? "untrusted" : null };
    }

    private static bool IsUntrustedReason(System.Text.Json.Nodes.JsonObject? r) =>
        ((string?)r?["reason"])?.Contains("isn't trusted") == true;

    /// <summary>The phone forgot its key: forget it here too.</summary>
    public async Task<object> RemoveAsync(ClientSession s)
    {
        lock (settings)
        {
            var p = settings.KnownPhones.FirstOrDefault(x => x.PhoneId == s.PhoneId);
            if (p != null) { p.UnlockKey = null; p.TrustedKey = null; settings.Save(); }
        }
        if (UnlockSetup.IsInstalled) await UnlockClient.Command("untrust", ("phoneId", s.PhoneId));
        await RefreshStatusAsync();
        Changed?.Invoke();
        return new { t = "unlock_remove", ok = true };
    }

    /// <summary>Tick / untick a phone in the PC window. Returns an error message, or null.</summary>
    /// <summary>Ticks (or unticks) a phone. A tick before the phone or the PC finished setting up is remembered
    /// and applied as soon as both are ready.</summary>
    public async Task<string?> SetTrustedAsync(KnownPhone phone, bool trusted)
    {
        JsonObject? r;
        if (trusted)
        {
            phone.PreApproved = true;
            settings.Save();
            if (phone.UnlockKey == null || LastStatus?["setUp"]?.GetValue<bool>() != true)
            {
                Changed?.Invoke();
                return null; // applied later (ApplyPreApprovalsAsync / EnrollAsync)
            }
            return await TrustAsync(phone);
        }
        phone.PreApproved = false;
        settings.Save();
        if (!IsTrusted(phone.PhoneId)) { Changed?.Invoke(); return null; }
        r = await UnlockClient.Command("untrust", ("phoneId", phone.PhoneId));
        if (r?["ok"]?.GetValue<bool>() == true) { phone.TrustedKey = null; settings.Save(); }
        await RefreshStatusAsync();
        Changed?.Invoke();
        return r?["ok"]?.GetValue<bool>() == true ? null : UnlockClient.Reason(r);
    }

    /// <summary>Trusts the phone's current key with the service; uses up its pre-approval.</summary>
    private async Task<string?> TrustAsync(KnownPhone phone)
    {
        if (phone.UnlockKey == null) return $"{phone.Name} hasn't set up fingerprint unlock yet.";
        var r = await UnlockClient.Command("trust", ("phoneId", phone.PhoneId), ("name", phone.Name), ("pub", phone.UnlockKey));
        if (r?["ok"]?.GetValue<bool>() == true)
        {
            phone.TrustedKey = phone.UnlockKey;
            phone.PreApproved = false;
            settings.Save();
        }
        await RefreshStatusAsync();
        Changed?.Invoke();
        return r?["ok"]?.GetValue<bool>() == true ? null : UnlockClient.Reason(r);
    }

    public bool IsTrusted(string phoneId) => IsTrusted(LastStatus, phoneId);

    /// <summary>After the password is saved: trusts phones that were ticked ahead of time and already sent a key.
    /// Returns the ids of phones whose status changed.</summary>
    public async Task<List<string>> ApplyPreApprovalsAsync()
    {
        var changed = new List<string>();
        await RefreshStatusAsync();
        if (LastStatus?["setUp"]?.GetValue<bool>() != true) return changed;
        List<KnownPhone> todo;
        lock (settings) todo = settings.KnownPhones.Where(p => p.PreApproved && p.UnlockKey != null).ToList();
        foreach (var p in todo)
            if (await TrustAsync(p) == null) changed.Add(p.PhoneId);
        await RefreshStatusAsync();
        Changed?.Invoke();
        return changed;
    }

    // ------------------------------------------------- lock-screen control

    /// <summary>Phone input may drive the lock screen (feature installed, allowed here and switched on).</summary>
    public bool LockInputActive => !Blocked && UnlockSetup.IsInstalled && LastStatus?["lockInput"]?.GetValue<bool>() == true;

    public async Task<string?> SetLockInputAsync(bool on)
    {
        var r = await UnlockClient.Command("set_lock_input", ("on", on));
        await RefreshStatusAsync();
        Changed?.Invoke();
        return r?["ok"]?.GetValue<bool>() == true ? null : UnlockClient.Reason(r);
    }

    /// <summary>1.5.2: a JPEG of the lock screen's part at this monitor (null if there's none to be had).</summary>
    public byte[]? LockShot(MonitorInfo mon, int maxW, int quality)
    {
        var r = UnlockClient.CommandOnce("lock_shot", 3000, ("x", mon.X), ("y", mon.Y), ("w", mon.Width), ("h", mon.Height), ("maxW", maxW), ("q", quality))
            .GetAwaiter().GetResult();
        if (r?["ok"]?.GetValue<bool>() != true || (string?)r["jpg"] is not { Length: > 0 } b64) return null;
        try { return Convert.FromBase64String(b64); } catch { return null; }
    }

    private System.IO.Pipes.NamedPipeClientStream? _stream;
    private System.IO.StreamWriter? _streamWriter;
    private readonly SemaphoreSlim _streamLock = new(1, 1);

    /// <summary>Sends one input command (raw JSON from the phone) to the lock-screen helper via the service.</summary>
    public async Task ForwardLockInputAsync(ReadOnlyMemory<byte> json)
    {
        await _streamLock.WaitAsync();
        try
        {
            if (_streamWriter == null || _stream is not { IsConnected: true })
            {
                _stream?.Dispose();
                _stream = new System.IO.Pipes.NamedPipeClientStream(".", UnlockServiceCore.AppPipeName, System.IO.Pipes.PipeDirection.InOut);
                await _stream.ConnectAsync(1500);
                _streamWriter = new System.IO.StreamWriter(_stream, new System.Text.UTF8Encoding(false)) { AutoFlush = true };
                var reader = new System.IO.StreamReader(_stream);
                await _streamWriter.WriteLineAsync("{\"cmd\":\"input_stream\"}");
                var reply = await reader.ReadLineAsync();
                if (reply == null || !reply.Contains("\"ok\":true")) { _streamWriter = null; return; }
            }
            await _streamWriter.WriteLineAsync(System.Text.Encoding.UTF8.GetString(json.Span));
        }
        catch
        {
            _streamWriter = null; // reconnect next time
        }
        finally { _streamLock.Release(); }
    }
}
