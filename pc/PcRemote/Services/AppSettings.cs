using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PcRemote.Services;

public sealed class KnownPhone
{
    public string PhoneId { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime LastSeen { get; set; }
    public string LastLink { get; set; } = "";

    /// <summary>Public key the phone sent when its owner set up fingerprint unlock; waits for a tick on the PC.</summary>
    public string? UnlockKey { get; set; }

    /// <summary>The key that was approved (ticked) on the PC; a different new key needs a new tick.</summary>
    public string? TrustedKey { get; set; }

    /// <summary>1.5.0, PCs ("pc-" ids): the fingerprint of its identity key when it was trusted; a PC with this id
    /// but another key isn't let in.</summary>
    public string? PcKey { get; set; }

    /// <summary>Allowed (on the PC) to connect over the internet.</summary>
    public bool RemoteAllowed { get; set; }

    /// <summary>Marked as "my phone": "Send to my phone" shows links on it.</summary>
    public bool MyPhone { get; set; }

    /// <summary>Allowed to send files to this PC (asked the first time it sends one).</summary>
    public bool FilesAllowed { get; set; }

    /// <summary>Ticked on the PC before the phone (or the PC) finished setting up: trusted as soon as it does.
    /// Used up by that first key; a later new key needs a new tick.</summary>
    public bool PreApproved { get; set; }
}

/// <summary>Another PC this PC connected to as a viewer.</summary>
public sealed class KnownPc
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>A name given here (Home › right-click › Rename); its own name is kept in <see cref="Name"/>.</summary>
    public string? Nickname { get; set; }
    public string Host { get; set; } = "";
    public int Port { get; set; } = AppSettings.DefaultPort;

    /// <summary>Its identity key, pinned on first connect.</summary>
    public string Fingerprint { get; set; } = "";

    /// <summary>SHA-256("id:password") hex, remembered after a successful sign-in (like the phone).</summary>
    public string? PasswordKey { get; set; }

    /// <summary>Its internet link key, from an invite link (lets this PC reach it from anywhere).</summary>
    public string? RemoteKey { get; set; }
    public DateTime LastUsed { get; set; }

    /// <summary>A friend: both PCs swapped cards (see Services/Friends.cs).</summary>
    public bool Friend { get; set; }

    /// <summary>Allowed to send files back to this PC while being viewed (asked the first time).</summary>
    public bool FilesAllowed { get; set; }
}

/// <summary>User settings, persisted to %APPDATA%\PcRemote\settings.json.</summary>
public sealed class AppSettings
{
    public const int DefaultPort = 47800;
    public const int DiscoveryPort = 47801;

    public string PcName { get; set; } = Environment.MachineName;

    /// <summary>Stable id of this PC; also used as the password salt.</summary>
    public string DeviceId { get; set; } = Guid.NewGuid().ToString("N")[..12];

    /// <summary>
    /// Hex SHA-256 of "{DeviceId}:{password}", or empty when no password is set.
    /// The password itself is never stored; phones prove they know it with an HMAC over a random nonce.
    /// </summary>
    public string PasswordKey { get; set; } = "";

    public int Port { get; set; } = DefaultPort;
    public bool BluetoothEnabled { get; set; } = true;

    /// <summary>A phone connected over Bluetooth that sends nothing for this many seconds is treated as gone (its app
    /// was closed or it went out of range). The phone app sends a heartbeat every 4 s while it's open.</summary>
    public int BluetoothSilentSeconds { get; set; } = 20;
    public bool AllowScreenView { get; set; } = true;

    /// <summary>Send the screen as H.264 video over Wi-Fi when the phone supports it (else JPEG pictures).</summary>
    public bool VideoStreaming { get; set; } = true;

    public bool AllowExtraScreen { get; set; } = true;

    /// <summary>"Access over the internet" (off by default). See Services/Remote/RemoteAccess.cs.</summary>
    public bool RemoteAccessEnabled { get; set; }

    /// <summary>Link key in the connect QR code (base64url, 32 bytes); empty until internet access is first turned on.</summary>
    public string RemoteKey { get; set; } = "";

    /// <summary>Router port opened for this PC (random, so it isn't the well-known one); 0 = not chosen yet.</summary>
    public int RemoteExternalPort { get; set; }

    /// <summary>Meeting-point server (ntfy-compatible); empty = https://ntfy.sh.</summary>
    public string RemoteMeetingPoint { get; set; } = "";

    /// <summary>How many phones may be connected at once; 0 = no limit.</summary>
    public int MaxPhones { get; set; } = 1;

    /// <summary>When full, a new phone may replace one that has been idle for <see cref="IdleTakeoverMinutes"/>.</summary>
    public bool TakeOverIdle { get; set; } = true;
    public const int IdleTakeoverMinutes = 5;
    public bool StartMinimized { get; set; }

    /// <summary>Optional App Store / TestFlight link shown to iPhone/iPad users on the install page.</summary>
    public string IosInstallUrl { get; set; } = "";

    /// <summary>The user explicitly allowed fingerprint unlock even though this PC looks company-managed.</summary>
    public bool UnlockOverrideManaged { get; set; }

    /// <summary>Every phone that has connected (newest first): shown in "Unlock with phone" to pick trusted ones.</summary>
    public List<KnownPhone> KnownPhones { get; set; } = [];

    /// <summary>Other PCs this PC has controlled (see Viewer/).</summary>
    public List<KnownPc> KnownPcs { get; set; } = [];

    /// <summary>"Be its screens" (1.4.0): the monitors last chosen (device names; empty = all) and whether this PC's
    /// mouse and keyboard work the other PC.</summary>
    public List<string> ScreensMonitors { get; set; } = [];
    public bool ScreensUseInput { get; set; }

    /// <summary>1.5.1: mouse across the screen edge while this PC's mouse works the other PC: where that PC is from
    /// this one ("left"/"right"), "" = off (Ctrl+Alt+Shift+M only).</summary>
    public string ScreensEdge { get; set; } = "";

    /// <summary>1.5.1: shared clipboard while being another PC's screens (text, pictures, files).</summary>
    public bool ScreensClipboard { get; set; } = true;

    /// <summary>1.5.1: the screens' picture: "performance" (smooth, 60 fps, lighter), "balanced", "quality" (sharp text).</summary>
    public string ScreensPicture { get; set; } = "balanced";
    /// <summary>The red-dot bar at the top while this PC is controlled or its screens used (1.4.4): its middle as a
    /// share of the screen's width (dragged left/right), and whether it's collapsed to the small tab.</summary>
    public double ControlledBarX { get; set; } = 0.5;
    public bool ControlledBarCollapsed { get; set; }
    /// <summary>1.4.5: the small bar (red dot and icons) instead of the full one.</summary>
    public bool ControlledBarSmall { get; set; }

    /// <summary>
    /// The saved entry for a PC, moved to the top (made if new). The same PC is one entry: the same id, or the same
    /// security key under another id (its PC Remote settings were reset); their friend mark, files permission,
    /// password and invite are kept. Call with this object locked.
    /// </summary>
    public KnownPc RememberPc(string id, string fingerprint)
    {
        var same = KnownPcs.Where(k => k.Id == id || (fingerprint.Length > 0 && string.Equals(k.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))).ToList();
        var keep = same.FirstOrDefault(k => k.Id == id) ?? same.FirstOrDefault() ?? new KnownPc { LastUsed = DateTime.Now };
        foreach (var o in same.Where(o => o != keep))
        {
            keep.Friend |= o.Friend;
            keep.FilesAllowed |= o.FilesAllowed;
            keep.RemoteKey ??= o.RemoteKey;
            keep.PasswordKey ??= o.PasswordKey;
            if (keep.Host.Length == 0) { keep.Host = o.Host; keep.Port = o.Port; }
            if (keep.Name.Length == 0) keep.Name = o.Name;
            KnownPcs.Remove(o);
        }
        keep.Id = id;
        if (keep.Fingerprint.Length == 0) keep.Fingerprint = fingerprint; // pinned: a different key later is refused
        KnownPcs.Remove(keep);
        KnownPcs.Insert(0, keep);
        return keep;
    }

    public bool HasPassword => !string.IsNullOrEmpty(PasswordKey);

    /// <summary>
    /// The password itself, DPAPI-encrypted for this Windows user, only so the PC app can show it again
    /// (masked, with a peek button). Phones never get it; they prove they know it via <see cref="PasswordKey"/>.
    /// </summary>
    public string ProtectedPassword { get; set; } = "";

    public void SetPassword(string? password)
    {
        PasswordKey = string.IsNullOrEmpty(password) ? "" : DeriveKey(DeviceId, password);
        ProtectedPassword = string.IsNullOrEmpty(password)
            ? ""
            : Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(
                Encoding.UTF8.GetBytes(password), null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
    }

    /// <summary>The saved password, or null if none is saved (or it was set by an older version).</summary>
    public string? GetPassword()
    {
        if (ProtectedPassword.Length == 0) return null;
        try
        {
            return Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(
                Convert.FromBase64String(ProtectedPassword), null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
        }
        catch { return null; }
    }

    public static string DeriveKey(string deviceId, string password) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{deviceId}:{password}"))).ToLowerInvariant();

    // ---- persistence ----

    /// <summary>Where settings and the identity key live. Tests set PCREMOTE_TEST_DATA to a folder of their own,
    /// so test runs never touch the real settings (devices seen, saved PCs, password).</summary>
    public static readonly string Dir =
        Environment.GetEnvironmentVariable("PCREMOTE_TEST_DATA") is { Length: > 0 } test
            ? test
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PcRemote");

    public static bool IsTestData => Environment.GetEnvironmentVariable("PCREMOTE_TEST_DATA") is { Length: > 0 };
    private static readonly string FilePath = Path.Combine(Dir, "settings.json");
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private static string BackupPath => FilePath + ".bak";
    // The PC's id on its own too (1.4.5): settings that can't be read no longer give this PC a new id (other PCs
    // knew it by the old one: they asked again, and listed it twice as trusted).
    private static string IdPath => Path.Combine(Dir, "device-id.txt");

    public static AppSettings Load()
    {
        bool existed = File.Exists(FilePath) || File.Exists(BackupPath);
        // The file, else the copy kept by the last save. A read can meet a save in progress: tried a few times.
        foreach (var path in new[] { FilePath, BackupPath })
        {
            for (int attempt = 0; attempt < 3 && File.Exists(path); attempt++)
            {
                try
                {
                    var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path));
                    if (s == null) break;
                    if (path != FilePath) Log.Write("Settings: settings.json couldn't be read; using the copy from the last save");
                    return Loaded(s);
                }
                catch (JsonException) { break; }
                catch (IOException) { Thread.Sleep(200); }
                catch (UnauthorizedAccessException) { Thread.Sleep(200); }
            }
        }

        // Nothing readable: start fresh, but keep the unreadable file and this PC's id.
        var fresh = new AppSettings();
        try
        {
            if (File.Exists(IdPath) && File.ReadAllText(IdPath).Trim() is { Length: >= 8 and <= 64 } id) fresh.DeviceId = id;
            if (File.Exists(FilePath)) File.Copy(FilePath, Path.Combine(Dir, $"settings.unreadable-{DateTime.Now:yyyyMMdd-HHmmss}.json"), true);
        }
        catch { }
        if (existed) Log.Write("Settings: couldn't be read; starting with defaults (the unreadable file is kept next to it)");
        fresh.Save();
        return fresh;
    }

    private static AppSettings Loaded(AppSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.PcName)) s.PcName = Environment.MachineName;
        if (s.Port is <= 0 or > 65535) s.Port = DefaultPort;
        s.MergeDuplicatePcs();
        s.Save();
        return s;
    }

    /// <summary>
    /// Saves without ever leaving a half-written settings.json (the app closed or updated mid-save): written to a new
    /// file first, then swapped in; the previous one is kept as settings.json.bak.
    /// </summary>
    /// <summary>
    /// Writes the settings safely (a new file swapped in, the previous kept as .bak). 1.5.1: one save at a time
    /// (the lock is the one callers take to change settings), and retried if a list was being changed meanwhile or
    /// the file was busy, instead of failing.
    /// </summary>
    public void Save()
    {
        lock (this)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    Directory.CreateDirectory(Dir);
                    string json = JsonSerializer.Serialize(this, JsonOpts);
                    string tmp = FilePath + ".tmp";
                    File.WriteAllText(tmp, json);
                    if (File.Exists(FilePath)) File.Replace(tmp, FilePath, BackupPath, ignoreMetadataErrors: true);
                    else File.Move(tmp, FilePath);
                    break;
                }
                catch (Exception ex) when (attempt < 4 && ex is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(50 * attempt);
                }
            }
            try { if (!File.Exists(IdPath) || File.ReadAllText(IdPath).Trim() != DeviceId) File.WriteAllText(IdPath, DeviceId); } catch { }
        }
    }

    /// <summary>
    /// Another PC listed twice as trusted: entries "pc-&lt;id&gt;" of the same name where one is a saved PC here and
    /// the other is left over from an old id of it (no saved PC). The leftovers go; their marks are kept.
    /// </summary>
    public void MergeDuplicatePcs()
    {
        var current = KnownPcs.Select(k => "pc-" + k.Id).ToHashSet();
        foreach (var group in KnownPhones.Where(p => p.PhoneId.StartsWith("pc-")).GroupBy(p => p.Name).Where(g => g.Count() > 1).ToList())
        {
            var keep = group.Where(p => current.Contains(p.PhoneId)).OrderByDescending(p => p.LastSeen).FirstOrDefault();
            if (keep == null) continue;
            foreach (var old in group.Where(p => p != keep && !current.Contains(p.PhoneId)))
            {
                keep.RemoteAllowed |= old.RemoteAllowed;
                keep.FilesAllowed |= old.FilesAllowed;
                KnownPhones.Remove(old);
            }
        }
    }
}
