using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PcRemote.Services;
using PcRemote.Services.Remote;

namespace PcRemote.Viewer;

/// <summary>
/// This PC controlling another PC running PC Remote: the same encrypted protocol a phone speaks
/// (docs/PROTOCOL.md), over the other PC's WebSocket or a punched UDP hole (over the internet).
/// </summary>
public sealed class PcClient : IAsyncDisposable
{
    private readonly IWire _wire;
    private SecureChannel? _sec;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly TaskCompletionSource<JsonElement> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<JsonElement>? _authReply;
    private string _nonce = "";
    private string? _closeReason;

    public string PcName { get; private set; } = "";
    public string PcId { get; private set; } = "";
    public string Fingerprint { get; private set; } = "";
    public bool NeedsPassword { get; private set; }
    public JsonElement Welcome { get; private set; }

    /// <summary>"Network" or "Internet".</summary>
    public string Link => _wire.Label;

    /// <summary>JSON messages from the other PC (on a background thread).</summary>
    public event Action<JsonElement>? Message;
    /// <summary>Screen frames (H.264 'V' packets or JPEG).</summary>
    public event Action<byte[]>? Frame;
    public event Action<string?>? Closed;

    /// <summary>Tests only: skip the direct addresses so the UDP hole gets used.</summary>
    internal static bool TestUdpOnly;

    private PcClient(IWire wire)
    {
        _wire = wire;
        wire.Received += OnReceived;
        wire.Closed += () =>
        {
            _first.TrySetException(new InvalidOperationException("The PC closed the connection."));
            _authReply?.TrySetException(new InvalidOperationException("The PC closed the connection."));
            Closed?.Invoke(_closeReason);
        };
    }

    // ------------------------------------------------------------------ connecting

    /// <summary>Same network: the other PC's WebSocket.</summary>
    public static async Task<PcClient> ConnectAsync(string host, int port, string? pinnedFingerprint, CancellationToken ct)
    {
        string h = host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
        var wire = await WsWire.ConnectAsync(new Uri($"ws://{h}:{port}/ws"), ct);
        return await HandshakeAsync(wire, pinnedFingerprint, ct);
    }

    /// <summary>
    /// Over the internet with an invite link: knock on the meeting point, then race the PC's direct addresses
    /// against UDP hole punching (like the phone).
    /// </summary>
    public static async Task<PcClient> ConnectRemoteAsync(string remoteKey, string? pinnedFingerprint, CancellationToken ct)
    {
        var offer = await RemoteKnock.KnockAsync(remoteKey, ct);
        if (TestUdpOnly) offer = offer with { WsUrls = [] };
        var done = new TaskCompletionSource<IWire>(TaskCreationOptions.RunContinuationsAsynchronously);
        int left = 0;
        Exception? last = null;
        void Lose(Exception e) { last = e; if (Interlocked.Decrement(ref left) == 0) done.TrySetException(last); }

        foreach (var url in offer.WsUrls)
        {
            Interlocked.Increment(ref left);
            _ = Task.Run(async () =>
            {
                try
                {
                    var w = await WsWire.ConnectAsync(new Uri(url), ct, label: "Internet");
                    if (!done.TrySetResult(w)) await w.DisposeAsync();
                }
                catch (Exception e) { Lose(e); }
            }, ct);
        }
        if (offer.Socket != null && offer.PcUdp.Count > 0)
        {
            Interlocked.Increment(ref left);
            _ = Task.Run(async () =>
            {
                var hole = await UdpLink.PunchAsync(offer.Socket, offer.PcUdp, offer.ConnId, offer.Tag, TimeSpan.FromSeconds(15), ct, role: 0);
                if (hole == null) { offer.Socket.Dispose(); Lose(new TimeoutException("Couldn't punch through to the PC (both routers are strict).")); return; }
                var w = new UdpWire(new UdpLink(offer.Socket, hole, offer.ConnId, role: 0));
                if (!done.TrySetResult(w)) await w.DisposeAsync();
            }, ct);
        }
        else offer.Socket?.Dispose();
        if (left == 0) throw new InvalidOperationException("The PC sent no address to connect to.");
        var wire = await done.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
        return await HandshakeAsync(wire, pinnedFingerprint, ct);
    }

    private static async Task<PcClient> HandshakeAsync(IWire wire, string? pinnedFingerprint, CancellationToken ct)
    {
        var c = new PcClient(wire);
        wire.Start();
        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        string myEpk = Convert.ToBase64String(SecureChannel.RawPublic(eph));
        await c.SendRawAsync(text: true, JsonSerializer.SerializeToUtf8Bytes(new { t = "hi", v = RemoteHost.ProtocolVersion, epk = myEpk }));
        JsonElement ch;
        try { ch = await c._first.Task.WaitAsync(TimeSpan.FromSeconds(8), ct); }
        catch { await c.DisposeAsync(); throw; }
        if (Str(ch, "t") == "denied") { await c.DisposeAsync(); throw new InvalidOperationException(Str(ch, "reason")); }
        if (Str(ch, "t") != "challenge") { await c.DisposeAsync(); throw new InvalidOperationException("That isn't a PC Remote PC."); }

        var (sec, fp) = SecureChannel.CompleteAsClient(eph, myEpk, Str(ch, "epk"), Str(ch, "idk"), Str(ch, "hsig"));
        if (pinnedFingerprint is { Length: > 0 } && !string.Equals(pinnedFingerprint, fp, StringComparison.OrdinalIgnoreCase))
        {
            await c.DisposeAsync();
            throw new CryptographicException("This isn't the PC you connected to before: its security key changed.");
        }
        c._sec = sec;
        c.Fingerprint = fp;
        c.PcName = Str(ch, "name");
        c.PcId = Str(ch, "id");
        c.NeedsPassword = ch.TryGetProperty("pw", out var pw) && pw.ValueKind == JsonValueKind.True;
        c._nonce = Str(ch, "nonce");
        return c;
    }

    /// <summary>
    /// Signs in. <paramref name="passwordKey"/> = SHA-256("&lt;pc id&gt;:&lt;password&gt;") hex (see <see cref="PasswordKey"/>);
    /// <paramref name="remoteKey"/> = the invite link's key (required over the internet).
    /// Returns null when signed in, else why not ("password" when the password is missing or wrong).
    /// </summary>
    public async Task<string?> LoginAsync(string? passwordKey, string? remoteKey = null, (int Screen, string Token)? further = null,
        object? request = null)
    {
        _authReply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = new Dictionary<string, object?>
        {
            ["t"] = "auth",
            ["dev"] = $"{Environment.MachineName} (PC)",
            ["pid"] = "pc-" + App.Current.Settings.DeviceId,
            ["recv"] = new[] { "files" }, // the PC being viewed can send files back (1.2.13+)
        };
        // A further screen of "Use its screens" (1.3.8): its own connection, tied to the main one by its secret.
        if (further is { } f)
        {
            a["dev"] = $"{Environment.MachineName} (PC) · screen {f.Screen}";
            a["pid"] = $"pc-{App.Current.Settings.DeviceId}/{f.Screen}";
            a["ct"] = f.Token;
        }
        if (NeedsPassword && passwordKey == null && !MayBeExpected) return "password";
        if (NeedsPassword && passwordKey != null)
        {
            using var h = new HMACSHA256(Convert.FromHexString(passwordKey));
            a["mac"] = Convert.ToHexString(h.ComputeHash(Encoding.UTF8.GetBytes(_nonce))).ToLowerInvariant();
        }
        if (remoteKey != null) a["rk"] = RemoteKnock.Proof(remoteKey, _nonce);
        SignAsThisPc(a);
        if (request != null) a["req"] = request;
        await SendAsync(a);
        // Over the internet the other PC may first ask the person there to allow this PC (up to 90 s).
        var r = await _authReply.Task.WaitAsync(TimeSpan.FromSeconds(100)); // the other PC may ask its user first (1.2.14)
        if (Str(r, "t") == "welcome") { Welcome = r; return null; }
        if (Str(r, "t") == "request") { RequestReply = r; return null; } // a request that needs no session (1.5.0)
        return Str(r, "code") == "password" ? "password" : Str(r, "reason");
    }

    /// <summary>The answer to a friend / "use its screens" request (1.5.0): {t:"request", ok, friend, card}.</summary>
    public JsonElement? RequestReply { get; private set; }

    /// <summary>
    /// 1.5.0: the other PC asked this PC to show its screens and lets it in without its password (it expects this
    /// PC for a few minutes), so signing in is tried without one first.
    /// </summary>
    public bool MayBeExpected { get; set; }

    /// <summary>
    /// 1.5.0: proves this is the PC its id says, with its identity key (a friend's id alone isn't secret): the
    /// public key, and a signature over the id and the other PC's nonce.
    /// </summary>
    private void SignAsThisPc(Dictionary<string, object?> auth)
    {
        string pid = (string)auth["pid"]!;
        byte[] sig = IdentityKey.Instance.SignData(Encoding.UTF8.GetBytes($"pcremote-pc|{pid}|{_nonce}"),
            HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        auth["pidk"] = Convert.ToBase64String(IdentityKey.PublicSpki);
        auth["pidsig"] = Convert.ToBase64String(sig);
    }

    public static string PasswordKey(string pcId, string password) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{pcId}:{password}"))).ToLowerInvariant();

    // ------------------------------------------------------------------ send / receive

    public Task SendAsync(object message) => SendSealedAsync(JsonSerializer.SerializeToUtf8Bytes(message));

    private async Task SendSealedAsync(byte[] json)
    {
        await _sendLock.WaitAsync();
        try
        {
            if (_sec == null) return;
            var blob = _sec.Seal(SecureChannel.JsonStream, json);
            var msg = new byte[blob.Length + 2];
            msg[0] = 0x45; msg[1] = SecureChannel.JsonStream;
            blob.CopyTo(msg, 2);
            await _wire.SendAsync(text: false, msg);
        }
        catch { }
        finally { _sendLock.Release(); }
    }

    private async Task SendRawAsync(bool text, byte[] data)
    {
        await _sendLock.WaitAsync();
        try { await _wire.SendAsync(text, data); }
        finally { _sendLock.Release(); }
    }

    private void OnReceived(bool text, byte[] data)
    {
        try
        {
            if (_sec == null)
            {
                if (text) _first.TrySetResult(JsonDocument.Parse(data).RootElement.Clone());
                return;
            }
            if (text || data.Length < 3 || data[0] != 0x45) return;
            var pt = _sec.Open(data[1], data.AsSpan(2));
            if (pt == null) { if (_sec.TooManyBad) _ = DisposeAsync(); return; }
            if (data[1] == SecureChannel.FrameStream) { Frame?.Invoke(pt); return; }

            var msg = JsonDocument.Parse(pt).RootElement.Clone();
            string t = Str(msg, "t");
            if (t is "welcome" or "denied" or "request" && _authReply != null) _authReply.TrySetResult(msg);
            if (t == "kicked") _closeReason = Str(msg, "reason");
            Message?.Invoke(msg);
        }
        catch (JsonException) { }
    }

    public ValueTask DisposeAsync() => _wire.DisposeAsync();

    public static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    // ------------------------------------------------------------------ wires

    /// <summary>What carries the messages: text (plaintext handshake) or binary (sealed) messages, in order.</summary>
    private interface IWire : IAsyncDisposable
    {
        string Label { get; }
        event Action<bool, byte[]>? Received;
        event Action? Closed;
        void Start();
        Task SendAsync(bool text, byte[] data);
    }

    private sealed class WsWire(ClientWebSocket ws, string label) : IWire
    {
        private readonly CancellationTokenSource _cts = new();
        public string Label => label;
        public event Action<bool, byte[]>? Received;
        public event Action? Closed;

        public static async Task<WsWire> ConnectAsync(Uri uri, CancellationToken ct, string label = "Network")
        {
            var ws = new ClientWebSocket();
            using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
            t.CancelAfter(TimeSpan.FromSeconds(6));
            try { await ws.ConnectAsync(uri, t.Token); }
            catch { ws.Dispose(); throw; }
            return new WsWire(ws, label);
        }

        public void Start() => _ = Task.Run(Loop);

        private async Task Loop()
        {
            var buf = new byte[64 * 1024];
            using var ms = new System.IO.MemoryStream();
            try
            {
                while (ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
                {
                    var r = await ws.ReceiveAsync(buf, _cts.Token);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    ms.Write(buf, 0, r.Count);
                    if (!r.EndOfMessage) continue;
                    var data = ms.ToArray();
                    ms.SetLength(0);
                    Received?.Invoke(r.MessageType == WebSocketMessageType.Text, data);
                }
            }
            catch { }
            Closed?.Invoke();
        }

        public async Task SendAsync(bool text, byte[] data)
        {
            if (ws.State != WebSocketState.Open) return;
            await ws.SendAsync(data, text ? WebSocketMessageType.Text : WebSocketMessageType.Binary, true, CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try
            {
                using var t = new CancellationTokenSource(1000);
                if (ws.State == WebSocketState.Open) await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", t.Token);
            }
            catch { }
            ws.Dispose();
        }
    }

    private sealed class UdpWire(UdpLink link) : IWire
    {
        public string Label => "Internet";
        public event Action<bool, byte[]>? Received;
        public event Action? Closed;

        public void Start()
        {
            link.Received += (kind, data) => Received?.Invoke(kind == 0, data);
            link.Closed += () => Closed?.Invoke();
            link.Start();
        }

        public Task SendAsync(bool text, byte[] data)
        {
            link.Send(text ? (byte)0 : (byte)1, data);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            link.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
