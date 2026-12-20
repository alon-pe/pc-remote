using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace PcRemote.Services;

/// <summary>
/// Bluetooth transport: the PC acts as a Bluetooth LE peripheral (GATT server), which works with both
/// Android and iOS. Phones write newline-delimited JSON to RX and receive replies as notifications on TX.
/// Screen view isn't offered over Bluetooth (too little bandwidth).
/// </summary>
public sealed class BleServer(RemoteHost host)
{
    public static readonly Guid ServiceUuid = Guid.Parse("7f1c0001-5b1e-4c6a-9d3e-2a6f9c1e0000");
    public static readonly Guid RxUuid = Guid.Parse("7f1c0002-5b1e-4c6a-9d3e-2a6f9c1e0000"); // phone -> PC
    public static readonly Guid TxUuid = Guid.Parse("7f1c0003-5b1e-4c6a-9d3e-2a6f9c1e0000"); // PC -> phone (notify)
    public static readonly Guid InfoUuid = Guid.Parse("7f1c0004-5b1e-4c6a-9d3e-2a6f9c1e0000"); // read: {name,id,pw}
    public static readonly Guid FrameUuid = Guid.Parse("7f1c0005-5b1e-4c6a-9d3e-2a6f9c1e0000"); // PC -> phone: screen JPEGs

    private GattServiceProvider? _provider;
    private GattLocalCharacteristic? _tx, _frames;
    private readonly ConcurrentDictionary<string, BleSession> _sessions = new();
    private readonly object _createGate = new();

    /// <summary>A phone that has sent nothing for this long is gone (Settings, default 20 s). The phone app sends a
    /// heartbeat every 4 s over Bluetooth; Windows often never reports that a phone left when its app was just
    /// closed. Bluetooth only: Wi-Fi connections have their own checks.</summary>
    private TimeSpan SilentLimit => TimeSpan.FromSeconds(Math.Clamp(host.Settings.BluetoothSilentSeconds, 10, 600));
    private Timer? _watch;

    public string Status { get; private set; } = "Off";
    public bool Running => _provider != null;

    public async Task StartAsync()
    {
        try
        {
            var adapter = await BluetoothAdapter.GetDefaultAsync();
            if (adapter == null) { Status = "No Bluetooth adapter"; return; }
            if (!adapter.IsLowEnergySupported || !adapter.IsPeripheralRoleSupported)
            {
                Status = "This PC's Bluetooth can't accept phone connections (no LE peripheral support)";
                return;
            }

            var result = await GattServiceProvider.CreateAsync(ServiceUuid);
            if (result.Error != BluetoothError.Success) { Status = $"Bluetooth error: {result.Error}"; return; }
            var provider = result.ServiceProvider;

            var rx = (await provider.Service.CreateCharacteristicAsync(RxUuid, new GattLocalCharacteristicParameters
            {
                CharacteristicProperties = GattCharacteristicProperties.Write | GattCharacteristicProperties.WriteWithoutResponse,
                WriteProtectionLevel = GattProtectionLevel.Plain,
                UserDescription = "Commands",
            })).Characteristic;
            rx.WriteRequested += OnWriteRequested;

            _tx = (await provider.Service.CreateCharacteristicAsync(TxUuid, new GattLocalCharacteristicParameters
            {
                CharacteristicProperties = GattCharacteristicProperties.Notify,
                ReadProtectionLevel = GattProtectionLevel.Plain,
                UserDescription = "Events",
            })).Characteristic;
            _tx.SubscribedClientsChanged += OnSubscribersChanged;

            var info = (await provider.Service.CreateCharacteristicAsync(InfoUuid, new GattLocalCharacteristicParameters
            {
                CharacteristicProperties = GattCharacteristicProperties.Read,
                ReadProtectionLevel = GattProtectionLevel.Plain,
                UserDescription = "Info",
            })).Characteristic;
            info.ReadRequested += OnInfoRead;

            // Screen frames get their own channel so a big picture never delays a small reply.
            _frames = (await provider.Service.CreateCharacteristicAsync(FrameUuid, new GattLocalCharacteristicParameters
            {
                CharacteristicProperties = GattCharacteristicProperties.Notify,
                ReadProtectionLevel = GattProtectionLevel.Plain,
                UserDescription = "Screen",
            })).Characteristic;
            _frames.SubscribedClientsChanged += (c, _) =>
                Log.Write($"BLE: picture subscribers now {c.SubscribedClients.Count} [{string.Join(", ", c.SubscribedClients.Select(x => $"max {x.MaxNotificationSize} B"))}]");

            provider.StartAdvertising(new GattServiceProviderAdvertisingParameters { IsConnectable = true, IsDiscoverable = true });
            _provider = provider;
            _watch = new Timer(_ => DropSilent(), null, 5000, 5000);
            Status = "Ready";
        }
        catch (Exception ex)
        {
            Status = $"Bluetooth unavailable: {ex.Message}";
        }
    }

    public void Stop()
    {
        _watch?.Dispose();
        _watch = null;
        foreach (var s in _sessions.Values) { host.Unregister(s); s.Shutdown(); }
        _sessions.Clear();
        try { _provider?.StopAdvertising(); } catch { }
        _provider = null;
        _tx = null;
        _frames = null;
        Status = "Off";
    }

    private async void OnInfoRead(GattLocalCharacteristic sender, GattReadRequestedEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            var req = await args.GetRequestAsync();
            if (req == null) return;
            var json = $"{{\"name\":{System.Text.Json.JsonSerializer.Serialize(host.Settings.PcName)},\"id\":\"{host.Settings.DeviceId}\",\"pw\":{(host.Settings.HasPassword ? "true" : "false")}}}";
            var w = new DataWriter();
            w.WriteBytes(Encoding.UTF8.GetBytes(json));
            req.RespondWithValue(w.DetachBuffer());
        }
        catch { }
        finally { deferral.Complete(); }
    }

    private async void OnWriteRequested(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            var req = await args.GetRequestAsync();
            if (req == null) return;
            var bytes = new byte[req.Value.Length];
            DataReader.FromBuffer(req.Value).ReadBytes(bytes);
            if (req.Option == GattWriteOption.WriteWithResponse) req.Respond();

            var id = args.Session.DeviceId.Id;
            // 1.5.6: one session per phone. GetOrAdd could run its factory twice when two writes came at once: the
            // extra session was registered but never got data, so the 20 s sign-in rule closed it, and closing it
            // dropped the phone's real session (mouse stuck, "disconnected" on the PC).
            BleSession session;
            lock (_createGate)
            {
                if (!_sessions.TryGetValue(id, out session!))
                {
                    Log.Write($"BLE: new phone connection {id}");
                    session = new BleSession(this, id, host);
                    _sessions[id] = session;
                    host.Register(session);
                }
            }
            session.LastHeard = DateTime.UtcNow;
            session.Incoming.Writer.TryWrite(bytes);
        }
        catch { }
        finally { deferral.Complete(); }
    }

    private void OnSubscribersChanged(GattLocalCharacteristic sender, object args)
    {
        var subscribed = sender.SubscribedClients.Select(c => c.Session.DeviceId.Id).ToHashSet();
        foreach (var (id, s) in _sessions)
        {
            if (subscribed.Contains(id)) s.WasSubscribed = true;
            else if (s.WasSubscribed && _sessions.TryRemove(id, out _))
            {
                Log.Write($"BLE: {(s.DeviceName.Length > 0 ? s.DeviceName : id)}'s Bluetooth link closed");
                host.Unregister(s);
                s.Shutdown();
            }
        }
    }

    internal async Task NotifyAsync(string deviceId, byte[] payload, bool frames = false, int mtu = 0)
    {
        var tx = frames ? _frames : _tx;
        if (tx == null) { if (frames) Log.Write("BLE frame: no frame characteristic"); return; }
        var client = tx.SubscribedClients.FirstOrDefault(c => c.Session.DeviceId.Id == deviceId);
        if (client == null)
        {
            if (frames) Log.Write($"BLE frame: phone not subscribed to pictures ({tx.SubscribedClients.Count} other subscribers)");
            return;
        }

        // Never send more than the phone can take: Windows' idea of the packet size can be larger than what
        // the phone actually negotiated, and oversized notifications get cut or dropped on the phone.
        int phoneMax = mtu > 3 ? mtu - 3 : 182;
        int chunk = Math.Clamp(Math.Min((int)client.MaxNotificationSize, phoneMax), 20, 512);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int sent = 0;
        // Keep a few pieces queued in the Bluetooth stack instead of waiting for each one, so every
        // connection event can carry data. They're queued in order, so they arrive in order.
        const int InFlight = 4;
        var pending = new Queue<Task<GattClientNotificationResult>>();
        async Task<bool> Drain(int keep)
        {
            while (pending.Count > keep)
            {
                var result = await pending.Dequeue();
                if (result.Status != GattCommunicationStatus.Success)
                {
                    Log.Write($"BLE {(frames ? "frame" : "msg")}: notification {sent + 1} failed: {result.Status} (protocol error {result.ProtocolError})");
                    return false;
                }
                sent++;
            }
            return true;
        }
        for (int i = 0; i < payload.Length; i += chunk)
        {
            var w = new DataWriter();
            w.WriteBytes(payload.AsSpan(i, Math.Min(chunk, payload.Length - i)).ToArray());
            pending.Enqueue(tx.NotifyValueAsync(w.DetachBuffer(), client).AsTask());
            if (!await Drain(InFlight - 1)) return;
        }
        if (!await Drain(0)) return;
        if (frames) Log.Write($"BLE frame: {payload.Length} bytes in {sent} pieces of {chunk} B, {sw.ElapsedMilliseconds} ms");
    }

    internal bool IsSubscribedToFrames(string deviceId) =>
        _frames?.SubscribedClients.Any(c => c.Session.DeviceId.Id == deviceId) == true;

    /// <summary>Phones that went quiet (app closed, out of range) leave Connected instead of staying there.</summary>
    private void DropSilent()
    {
        foreach (var (id, s) in _sessions)
        {
            if (DateTime.UtcNow - s.LastHeard < SilentLimit) continue;
            Log.Write($"BLE: {(s.DeviceName.Length > 0 ? s.DeviceName : id)} sent nothing for {SilentLimit.TotalSeconds:0} s; disconnected");
            Drop(id);
        }
    }

    internal void Drop(string deviceId)
    {
        if (_sessions.TryRemove(deviceId, out var s)) { host.Unregister(s); s.Shutdown(); }
    }

    /// <summary>Closes this one session only (never a newer one of the same phone).</summary>
    private void Drop(string deviceId, BleSession only)
    {
        if (_sessions.TryRemove(KeyValuePair.Create(deviceId, only))) Log.Write($"BLE: closed {(only.DeviceName.Length > 0 ? only.DeviceName : deviceId)}'s session");
        host.Unregister(only);
        only.Shutdown();
    }

    private sealed class BleSession : ClientSession
    {
        private readonly BleServer _server;
        private readonly string _deviceId;
        private readonly CancellationTokenSource _cts = new();
        private readonly SemaphoreSlim _sendLock = new(1, 1), _frameLock = new(1, 1);

        public Channel<byte[]> Incoming { get; } = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        public bool WasSubscribed { get; set; }
        public DateTime LastHeard { get; set; } = DateTime.UtcNow;

        public BleSession(BleServer server, string deviceId, RemoteHost host)
        {
            _server = server;
            _deviceId = deviceId;
            // Windows device ids end with the phone's Bluetooth address: "BluetoothLE#BluetoothLE<pc>-<phone>".
            var dash = deviceId.LastIndexOf('-');
            _address = dash >= 0 ? deviceId[(dash + 1)..].ToUpperInvariant() : "";
            _ = Task.Run(() => ReadLoop(host));
        }

        private readonly string _address;
        public override string Transport => "Bluetooth";
        public override string Address => _address;

        // Bluetooth is slow, so screen view runs in a low-quality, few-frames-per-second mode (see RemoteHost).
        public override bool SupportsScreen => true;
        public override bool IsSlowLink => true;

        public override string? ScreenUnavailableReason =>
            _server.IsSubscribedToFrames(_deviceId)
                ? null
                : "The phone isn't receiving pictures over Bluetooth. Disconnect and connect again (update the phone app if it's old).";

        /// <summary>
        /// Frames go out on their own characteristic as "PRF1" + 4-byte big-endian length + JPEG. Each frame starts
        /// a fresh notification, so the phone can resync on the marker if a piece is ever lost.
        /// </summary>
        public override async Task SendBinaryAsync(byte[] jpeg)
        {
            if (Secure is not { } sec) return; // pictures only ever go out encrypted
            byte[] data = sec.Seal(SecureChannel.FrameStream, jpeg);
            var payload = new byte[data.Length + 8];
            payload[0] = (byte)'P'; payload[1] = (byte)'R'; payload[2] = (byte)'F'; payload[3] = (byte)'1';
            payload[4] = (byte)(data.Length >> 24); payload[5] = (byte)(data.Length >> 16);
            payload[6] = (byte)(data.Length >> 8); payload[7] = (byte)data.Length;
            data.CopyTo(payload, 8);
            await _frameLock.WaitAsync();
            try { await _server.NotifyAsync(_deviceId, payload, frames: true, mtu: LinkMtu); }
            catch { }
            finally { _frameLock.Release(); }
        }

        private int _badLines;

        // Messages are newline-delimited because a long one (typed text) may span several BLE writes.
        private async Task ReadLoop(RemoteHost host)
        {
            var line = new List<byte>(256);
            try
            {
                await foreach (var chunk in Incoming.Reader.ReadAllAsync(_cts.Token))
                {
                    foreach (var b in chunk)
                    {
                        if (b == (byte)'\n')
                        {
                            if (line.Count > 0) await HandleLine(host, line.ToArray());
                            line.Clear();
                        }
                        else if (line.Count < 64 * 1024) line.Add(b);
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        /// <summary>After the handshake every line is {"e":"<b64 sealed blob>"}.</summary>
        private async Task HandleLine(RemoteHost host, byte[] line)
        {
            if (Secure is not { } sec)
            {
                await host.HandleAsync(this, line); // only the plaintext "hi"
                return;
            }
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(line);
                var pt = sec.Open(SecureChannel.JsonStream, Convert.FromBase64String(doc.RootElement.GetProperty("e").GetString()!));
                if (pt != null) await host.HandleAsync(this, pt);
                else if (sec.TooManyBad) { Log.Write($"BLE: {DeviceName} sent 3 messages in a row that couldn't be decrypted; disconnected"); Close(); }
            }
            catch
            {
                // A line that arrived broken (a lost Bluetooth write): note it, so stalls can be traced.
                if (++_badLines <= 20 || _badLines % 100 == 0) Log.Write($"BLE: unreadable message from {DeviceName} ({line.Length} bytes, #{_badLines})");
            }
        }

        public override async Task SendJsonAsync(object message)
        {
            byte[] json = Serialize(message);
            await _sendLock.WaitAsync();
            try
            {
                byte[] line = Secure is { } sec
                    ? Serialize(new { e = Convert.ToBase64String(sec.Seal(SecureChannel.JsonStream, json)) })
                    : json;
                await _server.NotifyAsync(_deviceId, [.. line, (byte)'\n'], mtu: LinkMtu);
            }
            catch { }
            finally { _sendLock.Release(); }
        }

        public override void Close() => _server.Drop(_deviceId, this);

        public void Shutdown() => _cts.Cancel();
    }
}
