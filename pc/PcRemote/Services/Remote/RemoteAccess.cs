using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PcRemote.Services.Remote;

/// <summary>
/// "Access over the internet" (docs/PROTOCOL.md, "Internet access").
///
/// The connect QR code carries a link key (rk, 32 random bytes). From it both sides derive
///   - a meeting-point topic on a public message service (ntfy.sh), where the phone knocks and the PC answers
///     with the addresses it can be reached at (router port opened with UPnP, IPv6, local network);
///   - an encryption key for those messages (only phones that scanned the code can read or write them);
///   - an auth key: internet connections must prove they have the link key, on top of the usual password.
/// The connection itself is the normal encrypted WebSocket, so the phone still checks this PC's identity key.
/// </summary>
public sealed class RemoteAccess : IDisposable
{
    public const string DefaultMeetingPoint = "https://ntfy.sh";
    private static readonly byte[] RdvAad = Encoding.UTF8.GetBytes("pcremote-rdv-v1");

    private readonly AppSettings _settings;
    private readonly RemoteHost _host;
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly Upnp _upnp = new();
    private CancellationTokenSource? _cts;
    private readonly HashSet<string> _seenKnocks = [];
    private DateTime _lastRefresh = DateTime.MinValue;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    public RemoteAccess(AppSettings settings, RemoteHost host)
    {
        _settings = settings;
        _host = host;
    }

    // ------------------------------------------------------------------ state

    public bool Enabled => TestKey != null || (_settings.RemoteAccessEnabled && _settings.RemoteKey.Length > 0);

    // Test switches (tests/pc/internet.mjs): a fixed link key without touching the settings, no router changes,
    // and loopback connections treated as coming from the internet.
    // Test switches: only in test copies (PCREMOTE_TEST_DATA), never in a normal install.
    private static readonly string? TestKey = RemoteHost.TestSwitch("PCREMOTE_TEST_REMOTE_KEY");
    private static readonly bool TestNoUpnp = RemoteHost.TestSwitch("PCREMOTE_TEST_NO_UPNP") == "1";
    private static readonly bool TestLoopbackIsRemote = RemoteHost.TestSwitch("PCREMOTE_TEST_LOOPBACK_REMOTE") == "1";

    /// <summary>One line for the PC window: is the PC reachable from the internet, and how.</summary>
    public string Status { get; private set; } = "Off";
    public bool Reachable { get; private set; }
    public event Action? StatusChanged;

    private IPAddress? _publicIp;
    private int _mappedPort;

    public void Start()
    {
        Stop();
        if (!Enabled) { SetStatus("Off", false); return; }
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        SetStatus("Starting…", false);
        _ = Task.Run(() => ListenLoop(ct));
        _ = Task.Run(() => RefreshLoop(ct));
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts = null;
        if (_mappedPort != 0)
        {
            int p = _mappedPort;
            _mappedPort = 0;
            _ = _upnp.DeleteMappingAsync(p); // close the router port again
        }
    }

    public void Dispose() => Stop();

    /// <summary>Turns internet access on/off; a new link key means phones must scan the code again.</summary>
    public void Configure(bool enabled, bool newKey = false)
    {
        if (enabled && (newKey || _settings.RemoteKey.Length == 0))
            _settings.RemoteKey = B64Url(RandomNumberGenerator.GetBytes(32));
        if (_settings.RemoteExternalPort == 0) _settings.RemoteExternalPort = RandomNumberGenerator.GetInt32(20000, 60000);
        _settings.RemoteAccessEnabled = enabled;
        _settings.Save();
        Start();
    }

    private void SetStatus(string s, bool reachable)
    {
        Status = s;
        Reachable = reachable;
        StatusChanged?.Invoke();
    }

    // ------------------------------------------------------------------ keys

    private byte[] LinkKey => FromB64Url(TestKey ?? _settings.RemoteKey);

    /// <summary>The link key as the codes carry it (rk=), while access from anywhere is on.</summary>
    public string? KeyText => Enabled ? TestKey ?? _settings.RemoteKey : null;

    public static string TopicFor(byte[] rk) =>
        "pcr" + Convert.ToHexString(SHA256.HashData([.. Encoding.UTF8.GetBytes("pcremote-topic|"), .. rk]))[..40].ToLowerInvariant();

    internal static byte[] Derive(byte[] rk, string info) => HKDF.DeriveKey(HashAlgorithmName.SHA256, rk, 32, [], Encoding.UTF8.GetBytes(info));

    /// <summary>What an internet phone must send in "auth" as "rk": HMAC of the challenge nonce with the auth key.</summary>
    public string ExpectedProof(string nonce)
    {
        using var h = new HMACSHA256(Derive(LinkKey, "pcremote-auth"));
        return Convert.ToHexString(h.ComputeHash(Encoding.UTF8.GetBytes(nonce))).ToLowerInvariant();
    }

    public static string Seal(byte[] rk, string json)
    {
        var key = Derive(rk, "pcremote-rdv");
        var nonce = RandomNumberGenerator.GetBytes(12);
        var pt = Encoding.UTF8.GetBytes(json);
        var ct = new byte[pt.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, 16)) aes.Encrypt(nonce, pt, ct, tag, RdvAad);
        return B64Url([.. nonce, .. ct, .. tag]);
    }

    public static string? Open(byte[] rk, string sealedText)
    {
        try
        {
            var b = FromB64Url(sealedText.Trim());
            if (b.Length < 28) return null;
            var key = Derive(rk, "pcremote-rdv");
            var pt = new byte[b.Length - 28];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(b.AsSpan(0, 12), b.AsSpan(12, pt.Length), b.AsSpan(b.Length - 16), pt, RdvAad);
            return Encoding.UTF8.GetString(pt);
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ meeting point

    private string MeetingPoint => (_settings.RemoteMeetingPoint.Length > 0 ? _settings.RemoteMeetingPoint : DefaultMeetingPoint).TrimEnd('/');

    /// <summary>
    /// Stays subscribed to this PC's topic; answers every valid knock with an offer. Uses ntfy's live stream;
    /// some networks (company proxies) hold streamed answers back, so if the stream doesn't open it polls instead.
    /// </summary>
    private async Task ListenLoop(CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(2);
        string since = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        while (!ct.IsCancellationRequested)
        {
            var rk = LinkKey;
            string url = $"{MeetingPoint}/{TopicFor(rk)}/json";
            bool streamOpened = false;
            try
            {
                // A proxy that buffers the stream never even returns the headers: give up after a few seconds.
                using var resp = await _http.GetAsync($"{url}?since={since}", HttpCompletionOption.ResponseHeadersRead, ct)
                    .WaitAsync(TimeSpan.FromSeconds(8), ct);
                resp.EnsureSuccessStatusCode();
                using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(ct));
                while (!ct.IsCancellationRequested)
                {
                    // ntfy says "open" right away and sends a keepalive every ~45 s.
                    var wait = streamOpened ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(6);
                    var line = await reader.ReadLineAsync(ct).AsTask().WaitAsync(wait, ct);
                    if (line == null) break;
                    if (line.Length == 0) continue;
                    var evt = JsonNode.Parse(line);
                    streamOpened = true;
                    delay = TimeSpan.FromSeconds(2);
                    if ((string?)evt?["id"] is { } id) since = id;
                    if ((string?)evt?["event"] != "message") continue;
                    _ = Task.Run(() => OnMessage(rk, (string?)evt["message"] ?? "", ct));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (TimeoutException) when (!streamOpened)
            {
                Log.Write("Internet access: the meeting point's live stream is held back on this network; polling instead");
                since = await PollLoop(url, since, ct); // returns only when cancelled
                continue;
            }
            catch (Exception ex)
            {
                Log.Write($"Internet access: meeting point ({MeetingPoint}) unreachable: {ex.Message}");
            }
            try { await Task.Delay(delay, ct); } catch { return; }
            delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 60));
        }
    }

    /// <summary>Asks the meeting point for new messages every few seconds (for networks that break live streams).</summary>
    private async Task<string> PollLoop(string url, string since, CancellationToken ct)
    {
        using var poll = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var rk = LinkKey;
                var text = await poll.GetStringAsync($"{url}?poll=1&since={since}", ct);
                foreach (var line in text.Split((char)10, StringSplitOptions.RemoveEmptyEntries))
                {
                    var evt = JsonNode.Parse(line);
                    if ((string?)evt?["id"] is { } id) since = id;
                    if ((string?)evt?["event"] == "message") _ = Task.Run(() => OnMessage(rk, (string?)evt["message"] ?? "", ct));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { Log.Write($"Internet access: polling the meeting point failed: {ex.Message}"); }
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch { break; }
        }
        return since;
    }

    private async Task OnMessage(byte[] rk, string text, CancellationToken ct)
    {
        var json = Open(rk, text);
        if (json == null) return; // someone else's, or garbage
        JsonNode? m;
        try { m = JsonNode.Parse(json); } catch { return; }
        if ((string?)m?["t"] != "knock") return; // our own offers come back too
        string id = (string?)m["id"] ?? "";
        long ts = (long?)m["ts"] ?? 0;
        if (id.Length == 0 || Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - ts) > 120) return;
        lock (_seenKnocks) if (!_seenKnocks.Add(id)) return;

        Log.Write("Internet access: a device knocked; sending this PC's addresses");
        // Re-check the router if the last check is old (or failed a while ago), but in the background: answer
        // right away (1.5.10). Waiting for the check (10 s or more) made the phone give up before the answer came,
        // and a PC whose check keeps failing never answered in time. Hole punching learns its own address below.
        var age = DateTime.UtcNow - _lastRefresh;
        if (age > TimeSpan.FromMinutes(5) || (!Reachable && age > TimeSpan.FromMinutes(1))) _ = RefreshAsync(ct);
        var offer = new JsonObject
        {
            ["t"] = "offer",
            ["re"] = id,
            ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["addrs"] = new JsonArray(Addresses().Select(a => (JsonNode)a).ToArray()),
        };

        // Hole punching: the phone sent the UDP addresses it can be reached at. Open a UDP socket here, learn
        // its public address (STUN), offer it, and both sides send to each other until a packet gets through.
        Socket? udp = null;
        Task<IPEndPoint?>? punch = null;
        uint cid = 0;
        if (m["udp"] is JsonArray phoneUdp && (long?)m["cid"] is long cidValue)
        {
            cid = (uint)cidValue;
            var candidates = phoneUdp.Select(x => IPEndPoint.TryParse((string?)x ?? "", out var ep) ? ep : null)
                .Where(ep => ep != null && ep.AddressFamily == AddressFamily.InterNetwork).Take(6).Cast<IPEndPoint>().ToList();
            if (candidates.Count > 0)
            {
                udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                try { udp.IOControl(-1744830452, [0], null); } catch { } // SIO_UDP_CONNRESET off: ignore ICMP errors
                udp.Bind(new IPEndPoint(IPAddress.Any, 0));
                var mapped = await Stun.MappedEndpointAsync(udp, ct);
                int localPort = ((IPEndPoint)udp.LocalEndPoint!).Port;
                var mine = new List<string>();
                if (mapped != null) mine.Add(mapped.ToString());
                mine.AddRange(WebServer.GetLocalIPv4().Take(3).Select(ip => $"{ip}:{localPort}"));
                offer["udp"] = new JsonArray(mine.Select(a => (JsonNode)a).ToArray());
                offer["cid"] = cid;
                var tag = UdpLink.PunchTag(Derive(rk, "pcremote-auth"), cid);
                punch = UdpLink.PunchAsync(udp, candidates, cid, tag, TimeSpan.FromSeconds(20), ct);
            }
        }
        await PublishAsync(rk, offer.ToJsonString(), ct);

        if (punch != null && udp != null)
        {
            var hole = await punch;
            if (hole == null)
            {
                Log.Write("Internet access: hole punching didn't get through (both routers too strict)");
                udp.Dispose();
                return;
            }
            Log.Write($"Internet access: punched through to {hole}");
            new UdpSession(new UdpLink(udp, hole, cid), _host).Start();
        }
    }

    private async Task PublishAsync(byte[] rk, string json, CancellationToken ct)
    {
        try
        {
            using var content = new StringContent(Seal(rk, json));
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(10000);
            (await _http.PostAsync($"{MeetingPoint}/{TopicFor(rk)}", content, cts.Token)).Dispose();
        }
        catch (Exception ex) { Log.Write($"Internet access: couldn't post to the meeting point: {ex.Message}"); }
    }

    /// <summary>Where this PC posts "come and connect" invites for one phone (the phone checks it while its app is open).</summary>
    public static string InviteTopicFor(byte[] rk, string phoneId) =>
        "pcr" + Convert.ToHexString(SHA256.HashData([.. Encoding.UTF8.GetBytes("pcremote-invite|"), .. rk, .. Encoding.UTF8.GetBytes("|" + phoneId)]))[..40].ToLowerInvariant();

    /// <summary>
    /// Asks a phone to connect: it shows "&lt;this PC&gt; invites you" while PC Remote is open on it. Needs access from
    /// anywhere (the phone knows this PC's link key from the Connect code). False if it couldn't be posted.
    /// </summary>
    public Task<bool> InviteAsync(string phoneId) => PostToPhoneAsync(phoneId, new JsonObject { ["t"] = "invite" });

    /// <summary>Leaves an encrypted message for one phone on the meeting point ("invite", or "share": a link to show).
    /// The phone reads it while PC Remote is open on it. False if it couldn't be posted.</summary>
    public async Task<bool> PostToPhoneAsync(string phoneId, JsonObject message)
    {
        if (!Enabled || phoneId.Length == 0) return false;
        var rk = LinkKey;
        message["id"] = _settings.DeviceId;
        message["n"] = _settings.PcName;
        message["ts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string json = message.ToJsonString();
        try
        {
            using var content = new StringContent(Seal(rk, json));
            using var cts = new CancellationTokenSource(10000);
            using var resp = await _http.PostAsync($"{MeetingPoint}/{InviteTopicFor(rk, phoneId)}", content, cts.Token);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            Log.Write($"Internet access: couldn't post to a phone: {ex.Message}");
            return false;
        }
    }

    /// <summary>Where a phone can try to reach this PC, best first: the opened router port, IPv6, local network.</summary>
    public List<string> Addresses()
    {
        int port = _settings.Port;
        var list = new List<string>();
        if (_publicIp != null && _mappedPort != 0) list.Add($"ws://{_publicIp}:{_mappedPort}/ws");
        foreach (var v6 in GlobalIPv6()) list.Add($"ws://[{v6}]:{port}/ws");
        foreach (var ip in WebServer.GetLocalIPv4().Take(3)) list.Add($"ws://{ip}:{port}/ws");
        return list;
    }

    // ------------------------------------------------------------------ router port

    private async Task RefreshLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await RefreshAsync(ct);
            try { await Task.Delay(TimeSpan.FromMinutes(25), ct); } catch { return; } // lease is 1 h
        }
    }

    /// <summary>Opens (or renews) the router port and checks the public address.</summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (!await _refreshLock.WaitAsync(0, ct)) { await _refreshLock.WaitAsync(ct); _refreshLock.Release(); return; }
        try
        {
            _lastRefresh = DateTime.UtcNow;
            var stunTask = Stun.PublicIPv4Async(ct);
            bool router = !TestNoUpnp && await _upnp.DiscoverAsync(ct);
            bool mapped = false;
            IPAddress? routerIp = null;
            if (router)
            {
                int ext = _settings.RemoteExternalPort;
                mapped = await _upnp.AddMappingAsync(ext, _settings.Port, 3600, ct);
                if (!mapped && _upnp.LastError == 718) // port taken by another device: pick another one
                {
                    ext = RandomNumberGenerator.GetInt32(20000, 60000);
                    mapped = await _upnp.AddMappingAsync(ext, _settings.Port, 3600, ct);
                    if (mapped) { _settings.RemoteExternalPort = ext; _settings.Save(); }
                }
                _mappedPort = mapped ? ext : 0;
                routerIp = await _upnp.GetExternalAddressAsync(ct);
            }
            var stunIp = await stunTask;
            _publicIp = stunIp ?? routerIp;
            bool v6 = GlobalIPv6().Any();

            string s;
            bool ok;
            if (mapped && routerIp != null && stunIp != null && !routerIp.Equals(stunIp))
            {
                s = $"The router opened a port, but your internet provider shares its address ({routerIp} vs {stunIp}), so it isn't reachable" +
                    (v6 ? ". Phones can still try IPv6." : ".");
                ok = v6;
            }
            else if (mapped)
            {
                s = $"Reachable from the internet at {_publicIp}:{_mappedPort} (port opened on {_upnp.RouterName ?? "the router"})";
                ok = true;
            }
            else if (v6)
            {
                s = router
                    ? $"The router ({_upnp.RouterName}) didn't allow opening a port (error {_upnp.LastError}). Phones will try this PC's IPv6 address."
                    : "The router doesn't offer UPnP. Phones will try this PC's IPv6 address.";
                ok = true;
            }
            else
            {
                // Hole punching still works with most home routers (the phone and PC meet through ntfy.sh).
                s = (router
                        ? $"The router ({_upnp.RouterName}) didn't allow opening a port (error {_upnp.LastError})"
                        : "No router with UPnP found") +
                    ". Phones and PCs will connect by hole punching, which works with most routers. Turning on UPnP in the router makes it more reliable.";
                ok = true;
            }
            Log.Write($"Internet access: {s}");
            SetStatus(s, ok);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Write($"Internet access: check failed: {ex.Message}");
            SetStatus($"Couldn't check the router: {ex.Message}", false);
        }
        finally { _refreshLock.Release(); }
    }

    // ------------------------------------------------------------------ addresses

    /// <summary>This PC's public (global unicast) IPv6 addresses.</summary>
    public static IEnumerable<IPAddress> GlobalIPv6() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(u => u.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetworkV6 && IsGlobalV6(a))
            .Distinct()
            .Take(3);

    private static bool IsGlobalV6(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return (b[0] & 0xE0) == 0x20; // 2000::/3
    }

    /// <summary>
    /// True when a connection comes from outside this PC's own networks (i.e. over the internet).
    /// Unlocking the PC and the install page are only for the local network.
    /// </summary>
    public static bool IsRemoteAddress(IPAddress? ip)
    {
        if (ip == null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return TestLoopbackIsRemote;
        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
            return !(b[0] == 10 || (b[0] == 172 && (b[1] & 0xF0) == 16) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254));
        if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || (b[0] & 0xFE) == 0xFC) return false; // fe80::/10, ULA fc00::/7
        // A global IPv6 address on one of this PC's own /64 networks is local too.
        return !GlobalIPv6().Any(mine => mine.GetAddressBytes().AsSpan(0, 8).SequenceEqual(b.AsSpan(0, 8)));
    }

    // ------------------------------------------------------------------ helpers

    public static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromB64Url(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }
}
