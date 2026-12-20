using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace PcRemote.Services.Remote;

/// <summary>
/// Connecting with a 6-digit code (docs/PROTOCOL.md, "Connect codes"), like Windows Quick Assist.
///
/// The PC shows a code. The phone or PC that types it posts a fresh public key on a meeting-point topic derived from
/// the code; this PC answers with its Connect link (the same as the QR code), encrypted with a key from both sides'
/// keys and the code. The code works once and for <see cref="Lifetime"/>. The device then connects as if it had scanned
/// the QR code, and the person at this PC is asked to allow it (every device that isn't trusted is).
/// </summary>
public sealed class ConnectCode : IDisposable
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private static readonly byte[] Aad = Encoding.UTF8.GetBytes("pcremote-code-v1");

    private readonly Func<string> _link;
    private readonly string _meetingPoint;
    private CancellationTokenSource? _cts;
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>The live code (6 digits), or null.</summary>
    public string? Code { get; private set; }
    public DateTime ExpiresAt { get; private set; }

    /// <summary>The code ended: used (the device's kind and name), expired or cancelled (null). On a background thread.</summary>
    public event Action<(string Kind, string Name)?>? Ended;

    /// <param name="link">This PC's Connect link (asked for when a device uses the code, so it's current).</param>
    public ConnectCode(Func<string> link, string meetingPoint)
    {
        _link = link;
        _meetingPoint = meetingPoint.TrimEnd('/');
    }

    public static string TopicFor(string code) =>
        "pcc" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("pcremote-code|" + code)))[..40].ToLowerInvariant();

    /// <summary>The key both sides seal the link with: ECDH secret, both public keys (the typing side's first), the code.</summary>
    public static byte[] BoxKey(byte[] shared, byte[] joinerEpk, byte[] holderEpk, string code) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, SHA256.HashData([.. joinerEpk, .. holderEpk]),
            Encoding.UTF8.GetBytes("pcremote-code|" + code));

    /// <summary>Only digits, 6 of them ("482 915" and "482-915" count).</summary>
    public static string? Clean(string typed)
    {
        var d = new string(typed.Where(char.IsAsciiDigit).ToArray());
        return d.Length == 6 ? d : null;
    }

    /// <summary>Makes a new code (any old one stops working) and waits for a device to use it.</summary>
    public string Start(string? fixedCode = null)
    {
        Stop(quiet: true);
        Code = fixedCode ?? RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        ExpiresAt = DateTime.UtcNow + Lifetime;
        _cts = new CancellationTokenSource(Lifetime);
        var ct = _cts.Token;
        string code = Code;
        _ = Task.Run(() => ListenAsync(code, ct));
        Log.Write("Connect code: made a new code");
        return code;
    }

    /// <summary>Cancels the code (Hide).</summary>
    public void Stop() => Stop(quiet: false);

    private void Stop(bool quiet)
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts == null) return;
        Code = null;
        cts.Cancel();
        cts.Dispose();
        if (!quiet) Ended?.Invoke(null);
    }

    public void Dispose() => Stop(quiet: true);

    private void Finish(CancellationToken ct, (string, string)? used)
    {
        var cts = _cts; // null or another token: cancelled with Hide or replaced by a new code
        if (cts == null || cts.Token != ct) return;
        _cts = null;
        Code = null;
        cts.Dispose();
        Ended?.Invoke(used);
    }

    /// <summary>The meeting point's live stream; some networks hold it back, then it polls every 5 s.</summary>
    private async Task ListenAsync(string code, CancellationToken ct)
    {
        string url = $"{_meetingPoint}/{TopicFor(code)}/json";
        string since = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeSeconds().ToString();
        bool poll = false, used = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (poll)
                    {
                        using var r = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                        var text = await r.GetStringAsync($"{url}?poll=1&since={since}", ct);
                        foreach (var line in text.Split((char)10, StringSplitOptions.RemoveEmptyEntries))
                        {
                            var (id, u) = await OnLine(code, line, used, ct);
                            since = id ?? since;
                            used |= u;
                        }
                        if (used) return;
                        await Task.Delay(5000, ct);
                        continue;
                    }
                    using var resp = await _http.GetAsync($"{url}?since={since}", HttpCompletionOption.ResponseHeadersRead, ct)
                        .WaitAsync(TimeSpan.FromSeconds(8), ct);
                    resp.EnsureSuccessStatusCode();
                    using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(ct));
                    bool opened = false;
                    while (!ct.IsCancellationRequested)
                    {
                        var line = await reader.ReadLineAsync(ct).AsTask().WaitAsync(opened ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(6), ct);
                        if (line == null) break;
                        opened = true;
                        if (line.Length > 0)
                        {
                            var (id, u) = await OnLine(code, line, used, ct);
                            since = id ?? since;
                            used |= u;
                        }
                        if (used) return;
                    }
                }
                catch (TimeoutException) when (!poll)
                {
                    Log.Write("Connect code: the meeting point's live stream is held back on this network; polling instead");
                    poll = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    Log.Write($"Connect code: meeting point unreachable: {ex.Message}");
                    try { await Task.Delay(3000, ct); } catch { break; }
                }
            }
        }
        finally
        {
            if (!used) Finish(ct, null); // expired (or replaced/cancelled: Finish ignores those)
        }
    }

    /// <summary>Handles one meeting-point line; returns its id (for "since") and whether it used the code.</summary>
    private async Task<(string? Id, bool Used)> OnLine(string code, string line, bool alreadyUsed, CancellationToken ct)
    {
        JsonNode? evt;
        try { evt = JsonNode.Parse(line); } catch { return (null, false); }
        string? id = (string?)evt?["id"];
        if ((string?)evt?["event"] != "message" || alreadyUsed) return (id, false);
        JsonNode? m;
        try { m = JsonNode.Parse((string?)evt!["message"] ?? ""); } catch { return (id, false); }
        if ((string?)m?["t"] != "codeknock") return (id, false); // our own answer comes back too
        string knockId = (string?)m["id"] ?? "", epkText = (string?)m["epk"] ?? "";
        long ts = (long?)m["ts"] ?? 0;
        if (knockId.Length == 0 || Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - ts) > 120) return (id, false);
        byte[] joinerEpk;
        try { joinerEpk = Convert.FromBase64String(epkText); } catch { return (id, false); }
        if (joinerEpk.Length != 65 || joinerEpk[0] != 4) return (id, false);

        string kind = (string?)m["kind"] == "pc" ? "pc" : "phone";
        string name = new string(((string?)m["n"] ?? "").Take(40).ToArray());
        try
        {
            string reply = Answer(code, knockId, joinerEpk, _link());
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(10000);
            using var resp = await _http.PostAsync($"{_meetingPoint}/{TopicFor(code)}", new StringContent(reply), cts.Token);
            resp.EnsureSuccessStatusCode();
        }
        catch (Exception ex)
        {
            Log.Write($"Connect code: couldn't answer: {ex.Message}");
            return (id, false);
        }
        Log.Write($"Connect code: used by {(name.Length > 0 ? name : "a device")} ({kind}); the code is gone now");
        Finish(ct, (kind, name));
        return (id, true);
    }

    /// <summary>The answer to a knock: this side's public key and the link, sealed for the knocking device only.</summary>
    public static string Answer(string code, string knockId, byte[] joinerEpk, string link)
    {
        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] mine = SecureChannel.RawPublic(eph);
        byte[] key = BoxKey(Agree(eph, joinerEpk), joinerEpk, mine, code);
        return new JsonObject
        {
            ["t"] = "codeoffer",
            ["re"] = knockId,
            ["epk"] = Convert.ToBase64String(mine),
            ["box"] = SealBox(key, new JsonObject { ["link"] = link }.ToJsonString()),
        }.ToJsonString();
    }

    private static byte[] Agree(ECDiffieHellman mine, byte[] otherRaw)
    {
        using var other = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = otherRaw[1..33], Y = otherRaw[33..65] },
        });
        return mine.DeriveRawSecretAgreement(other.PublicKey);
    }

    private static string SealBox(byte[] key, string json)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var pt = Encoding.UTF8.GetBytes(json);
        var ct = new byte[pt.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, 16)) aes.Encrypt(nonce, pt, ct, tag, Aad);
        return RemoteAccess.B64Url([.. nonce, .. ct, .. tag]);
    }

    private static string? OpenBox(byte[] key, string box)
    {
        try
        {
            var b = RemoteAccess.FromB64Url(box);
            if (b.Length < 28) return null;
            var pt = new byte[b.Length - 28];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(b.AsSpan(0, 12), b.AsSpan(12, pt.Length), b.AsSpan(b.Length - 16), pt, Aad);
            return Encoding.UTF8.GetString(pt);
        }
        catch { return null; }
    }

    /// <summary>
    /// The typing side (this PC controlling another one): posts a knock for the code and waits for the other PC's
    /// Connect link. Throws <see cref="TimeoutException"/> when nobody answers (wrong code, used, expired, PC off).
    /// </summary>
    public static async Task<string> JoinAsync(string code, string myName, CancellationToken ct,
        string meetingPoint = RemoteAccess.DefaultMeetingPoint, string kind = "pc")
    {
        string url = $"{meetingPoint.TrimEnd('/')}/{TopicFor(code)}";
        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] mine = SecureChannel.RawPublic(eph);
        string knockId = RemoteAccess.B64Url(RandomNumberGenerator.GetBytes(8));
        var knock = new JsonObject
        {
            ["t"] = "codeknock", ["id"] = knockId, ["epk"] = Convert.ToBase64String(mine), ["kind"] = kind, ["n"] = myName,
            ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        string since;
        try
        {
            using var resp = await http.PostAsync(url, new StringContent(knock.ToJsonString()), ct);
            resp.EnsureSuccessStatusCode();
            since = (string?)JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct))?["id"] ?? "30s";
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"Couldn't reach the internet meeting point (ntfy.sh): {ex.Message}");
        }

        var end = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < end)
        {
            await Task.Delay(900, ct);
            string text;
            try { text = await http.GetStringAsync($"{url}/json?poll=1&since={since}", ct); }
            catch (HttpRequestException) { continue; }
            foreach (var line in text.Split((char)10, StringSplitOptions.RemoveEmptyEntries))
            {
                JsonNode? m;
                try { m = JsonNode.Parse((string?)JsonNode.Parse(line)?["message"] ?? ""); } catch { continue; }
                if ((string?)m?["t"] != "codeoffer" || (string?)m["re"] != knockId) continue;
                byte[] theirs;
                try { theirs = Convert.FromBase64String((string?)m["epk"] ?? ""); } catch { continue; }
                if (theirs.Length != 65 || theirs[0] != 4) continue;
                var json = OpenBox(BoxKey(Agree(eph, theirs), mine, theirs, code), (string?)m["box"] ?? "");
                if (json == null) continue;
                if ((string?)JsonNode.Parse(json)?["link"] is { Length: > 0 } link) return link;
            }
        }
        throw new TimeoutException("No PC answered that code. Check the digits, or make a new code on the other PC (codes work once, for 10 minutes).");
    }
}
