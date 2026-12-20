using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace PcRemote.Services.Remote;

/// <summary>
/// A reliable, ordered message channel over one UDP "hole" (docs/PROTOCOL.md, "Internet access → hole punching").
/// Messages are split into segments of at most <see cref="SegmentPayload"/> bytes; the receiver acks with the next
/// expected sequence number plus a 64-bit map of what it already has after that, and the sender resends what's
/// missing (on timeout, or right away when three later segments arrived). A simple AIMD window keeps it from
/// flooding slow links. Same wire format on the phone (mobile/lib/udp_link.dart).
///
/// Packet: 'P' ‖ type u8 ‖ connection id u32 ‖ …
///   1 PUNCH / 2 PUNCH_OK: ‖ tag[8] (proves the link key) ‖ role u8 (0 phone, 1 PC)
///   3 DATA:  ‖ seq u32 ‖ flags u8 (bit0 first, bit1 last segment of a message) ‖ kind u8 (0 text, 1 binary) ‖ payload
///   4 ACK:   ‖ next expected seq u32 ‖ received-after bitmap u64
///   5 PING, 6 CLOSE
/// </summary>
public sealed class UdpLink : IDisposable
{
    public const byte Magic = 0x50;
    public const byte Punch = 1, PunchOk = 2, Data = 3, Ack = 4, Ping = 5, Close = 6;
    public const int SegmentPayload = 1150;

    private readonly Socket _socket;
    private readonly uint _conn;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts = new();
    public IPEndPoint Remote { get; private set; }

    // ---- sending
    private uint _nextSeq;
    private readonly Queue<(uint Seq, byte[] Packet)> _pending = new();
    private readonly SortedDictionary<uint, Outgoing> _inFlight = new();
    private double _cwnd = 32, _ssthresh = 512;
    private double _srtt = 0.2, _rttvar = 0.1; // seconds
    private uint _highestAcked;
    private DateTime _lastCut = DateTime.MinValue;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private sealed class Outgoing
    {
        public required byte[] Packet;
        public double SentAt;
        public int Tries;
    }

    // ---- receiving
    private uint _expected;
    private readonly Dictionary<uint, (byte Flags, byte Kind, byte[] Payload)> _ooo = new();
    private readonly MemoryStream _assembly = new();
    private byte _assemblyKind;
    private double _lastHeard, _lastSent;

    /// <summary>A whole message arrived: kind 0 = text, 1 = binary. Called in order, on one thread at a time.</summary>
    public event Action<byte, byte[]>? Received;
    public event Action? Closed;
    public bool IsClosed { get; private set; }

    /// <summary>0 = phone / viewer side, 1 = the controlled PC.</summary>
    public byte Role { get; }

    public UdpLink(Socket socket, IPEndPoint remote, uint connId, byte role = 1)
    {
        _socket = socket;
        Remote = remote;
        _conn = connId;
        Role = role;
        _lastHeard = _lastSent = Now;
    }

    private double Now => _clock.Elapsed.TotalSeconds;

    public void Start()
    {
        _ = Task.Run(ReceiveLoop);
        _ = Task.Run(TimerLoop);
    }

    public void Dispose()
    {
        if (IsClosed) return;
        try { SendRaw(Header(Close)); } catch { }
        Shutdown();
    }

    private void Shutdown()
    {
        lock (_gate)
        {
            if (IsClosed) return;
            IsClosed = true;
        }
        _cts.Cancel();
        try { _socket.Dispose(); } catch { }
        Closed?.Invoke();
    }

    // ------------------------------------------------------------------ send

    /// <summary>Queues one message (any size); it goes out as the window allows.</summary>
    public void Send(byte kind, ReadOnlySpan<byte> message)
    {
        lock (_gate)
        {
            if (IsClosed) return;
            int offset = 0;
            do
            {
                int n = Math.Min(SegmentPayload, message.Length - offset);
                byte flags = (byte)((offset == 0 ? 1 : 0) | (offset + n >= message.Length ? 2 : 0));
                var p = new byte[12 + n];
                WriteHeader(p, Data);
                BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(6), _nextSeq);
                p[10] = flags;
                p[11] = kind;
                message.Slice(offset, n).CopyTo(p.AsSpan(12));
                _pending.Enqueue((_nextSeq++, p));
                offset += n;
            } while (offset < message.Length);
            Pump();
        }
    }

    /// <summary>Sends queued segments while the window has room. Call under the lock.</summary>
    private void Pump()
    {
        while (_pending.Count > 0 && _inFlight.Count < (int)_cwnd)
        {
            var (seq, p) = _pending.Dequeue();
            _inFlight[seq] = new Outgoing { Packet = p, SentAt = Now, Tries = 1 };
            SendRaw(p);
        }
    }

    private double Rto => Math.Clamp(_srtt + 4 * _rttvar, 0.08, 2.0);

    private async Task TimerLoop()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(15, _cts.Token);
                double now = Now;
                lock (_gate)
                {
                    bool lost = false;
                    foreach (var o in _inFlight.Values)
                    {
                        if (now - o.SentAt < Rto * Math.Min(1 << Math.Min(o.Tries - 1, 4), 16)) continue;
                        o.SentAt = now;
                        o.Tries++;
                        SendRaw(o.Packet);
                        lost = true;
                    }
                    if (lost) CutWindow(timeout: true);
                    Pump();
                    if (now - _lastSent > 3) SendRaw(Header(Ping));
                }
                if (now - _lastHeard > 20) { Log.Write("Internet (UDP): the phone went quiet; closing"); Shutdown(); return; }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void CutWindow(bool timeout)
    {
        var now = DateTime.UtcNow;
        if (now - _lastCut < TimeSpan.FromSeconds(Math.Max(_srtt, 0.05))) return; // once per round trip
        _lastCut = now;
        _ssthresh = Math.Max(_cwnd / 2, 8);
        _cwnd = timeout ? Math.Max(_ssthresh / 2, 8) : _ssthresh;
    }

    private void OnAck(ReadOnlySpan<byte> p)
    {
        uint next = BinaryPrimitives.ReadUInt32BigEndian(p[6..]);
        ulong map = BinaryPrimitives.ReadUInt64BigEndian(p[10..]);
        double now = Now;
        lock (_gate)
        {
            int acked = 0;
            foreach (var seq in _inFlight.Keys.Where(s => s < next).ToList())
            {
                var o = _inFlight[seq];
                if (o.Tries == 1) Sample(now - o.SentAt);
                _inFlight.Remove(seq);
                acked++;
            }
            uint highest = next;
            for (int i = 0; i < 64; i++)
            {
                if ((map & (1UL << i)) == 0) continue;
                uint seq = next + 1 + (uint)i;
                highest = seq;
                if (_inFlight.Remove(seq, out var o)) { if (o.Tries == 1) Sample(now - o.SentAt); acked++; }
            }
            // Fast resend: segments the phone skipped while three later ones arrived.
            bool resent = false;
            foreach (var (seq, o) in _inFlight)
            {
                if (seq + 3 > highest) break;
                if (now - o.SentAt < _srtt) continue;
                o.SentAt = now; o.Tries++;
                SendRaw(o.Packet);
                resent = true;
            }
            if (resent) CutWindow(timeout: false);
            for (int i = 0; i < acked; i++)
                _cwnd = Math.Min(_cwnd < _ssthresh ? _cwnd + 1 : _cwnd + 1 / _cwnd, 2048);
            if (highest > _highestAcked) _highestAcked = highest;
            Pump();
        }
    }

    private void Sample(double rtt)
    {
        _rttvar = 0.75 * _rttvar + 0.25 * Math.Abs(_srtt - rtt);
        _srtt = 0.875 * _srtt + 0.125 * rtt;
    }

    // ------------------------------------------------------------------ receive

    private async Task ReceiveLoop()
    {
        var buf = new byte[2048];
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        while (!_cts.IsCancellationRequested)
        {
            SocketReceiveFromResult r;
            try { r = await _socket.ReceiveFromAsync(buf, SocketFlags.None, from, _cts.Token); }
            catch (OperationCanceledException) { return; }
            catch (SocketException) { continue; } // e.g. ICMP "port unreachable" from an old address
            catch (ObjectDisposedException) { return; }
            if (r.ReceivedBytes < 6 || buf[0] != Magic || BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(2)) != _conn) continue;
            if (!r.RemoteEndPoint.Equals(Remote)) continue; // only the peer we punched through to
            _lastHeard = Now;
            if (!Dispatch(buf, r.ReceivedBytes)) return;
        }
    }

    /// <summary>Handles one packet from the peer; false once the link is closed.</summary>
    private bool Dispatch(byte[] buf, int length)
    {
        var p = buf.AsSpan(0, length);
        switch (p[1])
        {
            case Data when p.Length >= 12: OnData(p); break;
            case Ack when p.Length >= 18: OnAck(p); break;
            case Punch: { var ok = p.ToArray(); ok[1] = PunchOk; ok[^1] = Role; SendRaw(ok); break; } // late punches: answer
            case Close: Shutdown(); return false;
        }
        return true;
    }

    private void OnData(ReadOnlySpan<byte> p)
    {
        uint seq = BinaryPrimitives.ReadUInt32BigEndian(p[6..]);
        var deliver = new List<(byte, byte[])>();
        lock (_gate)
        {
            if (seq >= _expected && seq - _expected < 4096 && !_ooo.ContainsKey(seq))
                _ooo[seq] = (p[10], p[11], p[12..].ToArray());
            while (_ooo.Remove(_expected, out var seg))
            {
                _expected++;
                if ((seg.Flags & 1) != 0) { _assembly.SetLength(0); _assemblyKind = seg.Kind; }
                _assembly.Write(seg.Payload);
                if ((seg.Flags & 2) != 0) deliver.Add((_assemblyKind, _assembly.ToArray()));
            }
            // Ack: next expected + which of the following 64 are already here.
            ulong map = 0;
            for (int i = 0; i < 64; i++) if (_ooo.ContainsKey(_expected + 1 + (uint)i)) map |= 1UL << i;
            var a = new byte[18];
            WriteHeader(a, Ack);
            BinaryPrimitives.WriteUInt32BigEndian(a.AsSpan(6), _expected);
            BinaryPrimitives.WriteUInt64BigEndian(a.AsSpan(10), map);
            SendRaw(a);
        }
        foreach (var (kind, msg) in deliver)
        {
            try { Received?.Invoke(kind, msg); } catch (Exception ex) { Log.Write($"Internet (UDP): message handler failed: {ex.Message}"); }
        }
    }

    // ------------------------------------------------------------------ helpers

    private byte[] Header(byte type)
    {
        var b = new byte[6];
        WriteHeader(b, type);
        return b;
    }

    private void WriteHeader(byte[] b, byte type)
    {
        b[0] = Magic;
        b[1] = type;
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(2), _conn);
    }

    private void SendRaw(byte[] p)
    {
        try { _socket.SendTo(p, Remote); _lastSent = Now; }
        catch { /* the link timer notices if this keeps failing */ }
    }

    // ------------------------------------------------------------------ punching

    /// <summary>The 8-byte tag in PUNCH packets: proves the sender has the link key.</summary>
    public static byte[] PunchTag(byte[] authKey, uint connId)
    {
        using var h = new System.Security.Cryptography.HMACSHA256(authKey);
        return h.ComputeHash(System.Text.Encoding.UTF8.GetBytes($"punch|{connId}"))[..8];
    }

    /// <summary>A valid PUNCH / PUNCH_OK for this connection, sent by <paramref name="role"/> (0 phone, 1 PC).</summary>
    public static bool IsPunchFrom(byte[] buf, int length, uint connId, byte[] tag, byte role)
    {
        var p = buf.AsSpan(0, length);
        return p.Length == 15 && p[0] == Magic && (p[1] == Punch || p[1] == PunchOk)
               && BinaryPrimitives.ReadUInt32BigEndian(p[2..]) == connId && p.Slice(6, 8).SequenceEqual(tag) && p[14] == role;
    }

    public static byte[] PunchPacket(byte type, uint connId, byte[] tag, byte role)
    {
        var p = new byte[15];
        p[0] = Magic; p[1] = type;
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(2), connId);
        tag.CopyTo(p, 6);
        p[14] = role;
        return p;
    }

    /// <summary>
    /// PC side of the punch: sends PUNCH to every address the phone listed every 100 ms until a valid PUNCH or
    /// PUNCH_OK from the phone arrives (that address is the hole). Returns it, or null after <paramref name="timeout"/>.
    /// </summary>
    public static async Task<IPEndPoint?> PunchAsync(Socket socket, IEnumerable<IPEndPoint> candidates, uint connId, byte[] tag, TimeSpan timeout,
        CancellationToken ct, byte role = 1)
    {
        var targets = candidates.ToList();
        var punch = PunchPacket(Punch, connId, tag, role);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        IPEndPoint? found = null;
        var sender = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested && found == null)
                {
                    foreach (var t in targets) { try { socket.SendTo(punch, t); } catch { } }
                    await Task.Delay(100, cts.Token);
                }
            }
            catch (OperationCanceledException) { }
        });
        var buf = new byte[64];
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (found == null && !cts.IsCancellationRequested)
            {
                SocketReceiveFromResult r;
                try { r = await socket.ReceiveFromAsync(buf, SocketFlags.None, from, cts.Token); }
                catch (SocketException) { continue; }
                if (!IsPunchFrom(buf, r.ReceivedBytes, connId, tag, role: (byte)(1 - role))) continue;
                found = (IPEndPoint)r.RemoteEndPoint;
                var ok = PunchPacket(PunchOk, connId, tag, role);
                for (int i = 0; i < 3; i++) socket.SendTo(ok, found);
            }
        }
        catch (OperationCanceledException) { }
        await sender;
        return found;
    }
}
