using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using PcRemote.Installer;

namespace PcRemote.Services;

/// <summary>
/// Updates from the GitHub release. Each release has latest.json (made by publish.cmd): the versions, the SHA-256 of
/// PcRemote-Setup.exe and PcRemote.apk, and an RSA signature made with the release key. This build embeds the key's
/// public certificate, so a changed or fake latest.json (or a changed download) is refused.
/// Builds made without the release key (update-key.cer missing) never check.
/// </summary>
public static class UpdateCheck
{
    public const string ReleasesPage = "https://github.com/alon-pe/pc-remote/releases/latest";
    private const string DownloadBase = "https://github.com/alon-pe/pc-remote/releases/latest/download/";

    /// <summary>Tests (test copies only) point it at a local server.</summary>
    private static string BaseUrl => RemoteHost.TestSwitch("PCREMOTE_TEST_UPDATE_URL") ?? DownloadBase;

    public sealed record Release(string Version, string SetupSha256, string PhoneVersion, string PhoneSha256);

    private static readonly Lazy<X509Certificate2?> Key = new(() =>
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("update-key.cer");
        if (s == null) return null;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return new X509Certificate2(ms.ToArray());
    });

    public static bool Enabled => Key.Value != null;

    /// <summary>This app's version (e.g. 1.7.11).</summary>
    public static Version Current =>
        Version.TryParse((Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "")
            .Split('+')[0], out var v) ? v : new Version(0, 0);

    /// <summary>A newer release than this app, once a check found one.</summary>
    public static Release? Available { get; private set; }
    public static event Action? Changed;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private static Timer? _timer;

    /// <summary>Checks a minute after start, then once a day.</summary>
    public static void Start()
    {
        if (!Enabled || _timer != null) return;
        _timer = new Timer(_ => _ = CheckQuietlyAsync(), null, TimeSpan.FromMinutes(1), TimeSpan.FromHours(24));
    }

    private static async Task CheckQuietlyAsync()
    {
        try { await CheckAsync(); }
        catch (Exception ex) { Log.Write($"Update check: {ex.Message}"); }
    }

    /// <summary>Reads and checks latest.json. Returns the release if it's newer than this app, else null.</summary>
    public static async Task<Release?> CheckAsync()
    {
        if (!Enabled) return null;
        var json = await Http.GetStringAsync(BaseUrl + "latest.json");
        var r = Parse(json);
        bool newer = Version.TryParse(r.Version, out var v) && v > Current;
        if (newer && Available?.Version != r.Version)
        {
            Available = r;
            Log.Write($"Update available: {r.Version}");
            Changed?.Invoke();
        }
        return newer ? r : null;
    }

    /// <summary>The text the release key signs. Must match tools/releasesign and update_check.dart.</summary>
    public static string Signed(Release r) =>
        $"pcremote-update-1\npc {r.Version} {r.SetupSha256}\nphone {r.PhoneVersion} {r.PhoneSha256}";

    /// <summary>Parses latest.json and checks its signature; throws if it isn't genuine.</summary>
    public static Release Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string S(string a, string b) => root.GetProperty(a).GetProperty(b).GetString() ?? "";
        var r = new Release(S("pc", "version"), S("pc", "sha256").ToLowerInvariant(), S("phone", "version"), S("phone", "sha256").ToLowerInvariant());
        var sig = Convert.FromBase64String(root.GetProperty("sig").GetString() ?? "");
        using var rsa = Key.Value?.GetRSAPublicKey() ?? throw new InvalidOperationException("No update key in this build.");
        if (!rsa.VerifyData(Encoding.UTF8.GetBytes(Signed(r)), sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new InvalidDataException("The update file's signature is wrong.");
        return r;
    }

    private static string DownloadDir => Path.Combine(Path.GetTempPath(), "PcRemote-update");

    /// <summary>Downloads PcRemote-Setup.exe and checks it against the signed checksum. Returns its path.</summary>
    public static async Task<string> DownloadAsync(Release r, IProgress<int>? percent = null, CancellationToken ct = default)
    {
        try { if (Directory.Exists(DownloadDir)) Directory.Delete(DownloadDir, true); } catch { }
        Directory.CreateDirectory(DownloadDir);
        string path = Path.Combine(DownloadDir, $"PcRemote-Setup-{r.Version}.exe");
        using (var resp = await Http.GetAsync(BaseUrl + "PcRemote-Setup.exe", HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? -1, done = 0;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(path);
            var buf = new byte[81920];
            int n, last = -1;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                int p = total > 0 ? (int)(done * 100 / total) : -1;
                if (p != last) { percent?.Report(p); last = p; }
            }
        }
        string sha;
        await using (var f = File.OpenRead(path)) sha = Convert.ToHexString(await SHA256.HashDataAsync(f, ct)).ToLowerInvariant();
        if (sha != r.SetupSha256)
        {
            try { File.Delete(path); } catch { }
            throw new InvalidDataException("The downloaded file doesn't match the release. Nothing was installed.");
        }
        return path;
    }

    /// <summary>The installed copy updates itself; a portable copy just opens the releases page.</summary>
    public static bool CanInstall => Installation.IsRunningInstalledCopy;

    /// <summary>Starts the downloaded setup in update mode; it waits for this app to exit, installs, and starts it again.</summary>
    public static void StartInstall(string setupPath)
    {
        Process.Start(new ProcessStartInfo(setupPath, $"--update --wait {Environment.ProcessId}") { UseShellExecute = false });
        Log.Write($"Updating with {setupPath}");
    }

    /// <summary>"--update --wait &lt;pid&gt;": runs from the downloaded setup. Keeps the user's choices (desktop shortcut,
    /// start with Windows, administrator mode) and settings, then starts the new version.</summary>
    public static int RunUpdateStep(string[] args)
    {
        try
        {
            int i = Array.IndexOf(args, "--wait");
            if (i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out int pid))
            {
                try { Process.GetProcessById(pid).WaitForExit(30000); } catch { /* already gone */ }
            }
            foreach (var p in Installation.RunningCopies())
            {
                try { p.Kill(); p.WaitForExit(5000); } catch { }
            }
            Installation.Update(new Progress<string>(_ => { }));
            Process.Start(new ProcessStartInfo(Installation.InstalledExe, "--show") { UseShellExecute = true });
            Log.Write("Update installed");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write($"Update failed: {ex.Message}");
            System.Windows.MessageBox.Show($"PC Remote couldn't update: {ex.Message}\n\nDownload it again from {ReleasesPage}", "PC Remote");
            return 1;
        }
    }

    /// <summary>"--update-test [report]" (test copies): check, download and verify, without installing.</summary>
    public static void SelfTest(string report)
    {
        var lines = new List<string>();
        void Ok(bool c, string m) => lines.Add($"{(c ? "PASS" : "FAIL")}  {m}");
        try
        {
            Ok(Enabled, Enabled ? $"this build has the update key ({Key.Value!.Subject})" : "no update key in this build");
            var r = CheckAsync().GetAwaiter().GetResult();
            Ok(r != null, r != null ? $"newer release found: PC {r.Version}, phone {r.PhoneVersion} (this is {Current})" : "no newer release found");
            if (r != null)
            {
                var path = DownloadAsync(r).GetAwaiter().GetResult();
                Ok(File.Exists(path), $"downloaded and checksum matches ({new FileInfo(path).Length:N0} bytes)");
            }
        }
        catch (Exception ex) { Ok(false, $"{ex.GetType().Name}: {ex.Message}"); }
        File.WriteAllLines(report, lines);
    }
}
