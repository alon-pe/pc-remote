import 'dart:async';
import 'dart:collection';
import 'dart:convert';
import 'dart:io';
import 'dart:math';
import 'dart:typed_data';

import 'package:crypto/crypto.dart' as hashes;

/// Reliable, ordered messages over one punched UDP hole. Same wire format as the PC
/// (pc/PcRemote/Services/Remote/UdpLink.cs):
///   'P' ‖ type ‖ conn id u32 ‖ …
///   1 PUNCH / 2 PUNCH_OK: ‖ tag[8] ‖ role (0 phone, 1 PC)
///   3 DATA: ‖ seq u32 ‖ flags (bit0 first, bit1 last) ‖ kind (0 text, 1 binary) ‖ payload (≤ 1150 B)
///   4 ACK:  ‖ next expected seq u32 ‖ received-after bitmap u64
///   5 PING, 6 CLOSE
/// One UDP socket, listened to once; packets go to whoever is using it right now (STUN, the punch, the link).
class UdpPort {
  UdpPort._(this.socket) {
    socket.listen((e) {
      if (e != RawSocketEvent.read) return;
      Datagram? d;
      while ((d = socket.receive()) != null) {
        onPacket?.call(d!);
      }
    }, onError: (_) {}, onDone: () => onClosed?.call());
  }

  static Future<UdpPort> bind() async => UdpPort._(await RawDatagramSocket.bind(InternetAddress.anyIPv4, 0));

  final RawDatagramSocket socket;
  void Function(Datagram d)? onPacket;
  void Function()? onClosed;

  int get port => socket.port;
  void send(List<int> p, InternetAddress a, int port) {
    try {
      socket.send(p, a, port);
    } catch (_) {}
  }

  void close() => socket.close();
}

class UdpLink {
  /// [role]: 0 = the side that knocked (a phone connecting to a PC), 1 = the side that answered (a PC, or a phone
  /// watching another phone). Late punches are answered as this role.
  UdpLink(this._port, this.remote, this.remotePort, this.connId, {this.role = 0}) {
    _port.onPacket = _onPacket;
    _port.onClosed = _shutdown;
    _timer = Timer.periodic(const Duration(milliseconds: 15), (_) => _tick());
    _lastHeard = _lastSent = _now;
  }

  static const magic = 0x50;
  static const punch = 1, punchOk = 2, data = 3, ack = 4, ping = 5, close = 6;
  static const segmentPayload = 1150;

  final UdpPort _port;
  final InternetAddress remote;
  final int remotePort;
  final int connId;
  final int role;
  late final Timer _timer;
  final _clock = Stopwatch()..start();
  double get _now => _clock.elapsedMicroseconds / 1e6;

  final _messages = StreamController<(int, Uint8List)>.broadcast();
  final _closed = Completer<void>();

  /// Whole messages: (kind, bytes). kind 0 = text, 1 = binary.
  Stream<(int, Uint8List)> get messages => _messages.stream;
  Future<void> get closed => _closed.future;
  bool get isClosed => _closed.isCompleted;

  // ---- sending
  int _nextSeq = 0;
  final _pending = Queue<(int, Uint8List)>();
  final _inFlight = SplayTreeMap<int, _Out>();
  double _cwnd = 32, _ssthresh = 512, _srtt = 0.2, _rttvar = 0.1;
  double _lastCut = -1;
  double _lastHeard = 0, _lastSent = 0;

  // ---- receiving
  int _expected = 0;
  final _ooo = <int, (int, int, Uint8List)>{};
  final _assembly = BytesBuilder(copy: false);
  int _assemblyKind = 0;

  void send(int kind, List<int> message) {
    if (isClosed) return;
    var offset = 0;
    do {
      final n = min(segmentPayload, message.length - offset);
      final flags = (offset == 0 ? 1 : 0) | (offset + n >= message.length ? 2 : 0);
      final p = Uint8List(12 + n);
      _header(p, data);
      ByteData.sublistView(p).setUint32(6, _nextSeq);
      p[10] = flags;
      p[11] = kind;
      p.setRange(12, 12 + n, message, offset);
      _pending.add((_nextSeq++, p));
      offset += n;
    } while (offset < message.length);
    _pump();
  }

  void _pump() {
    while (_pending.isNotEmpty && _inFlight.length < _cwnd.toInt()) {
      final (seq, p) = _pending.removeFirst();
      _inFlight[seq] = _Out(p, _now);
      _raw(p);
    }
  }

  double get _rto => (_srtt + 4 * _rttvar).clamp(0.08, 2.0);

  void _tick() {
    if (isClosed) return;
    final now = _now;
    var lost = false;
    for (final o in _inFlight.values) {
      if (o.tries >= 1 && now - o.sentAt < _rto * min(1 << min(o.tries - 1, 4), 16)) continue;
      o.sentAt = now;
      o.tries++;
      _raw(o.packet);
      lost = true;
    }
    if (lost) _cut(timeout: true);
    _pump();
    if (now - _lastSent > 3) _raw(_headerOnly(ping));
    if (now - _lastHeard > 20) _shutdown();
  }

  void _cut({required bool timeout}) {
    final now = _now;
    if (now - _lastCut < max(_srtt, 0.05)) return;
    _lastCut = now;
    _ssthresh = max(_cwnd / 2, 8);
    _cwnd = timeout ? max(_ssthresh / 2, 8) : _ssthresh;
  }

  void _onAck(Uint8List p) {
    final bd = ByteData.sublistView(p);
    final next = bd.getUint32(6);
    final map = bd.getUint64(10);
    final now = _now;
    var acked = 0;
    for (final seq in _inFlight.keys.where((s) => s < next).toList()) {
      final o = _inFlight.remove(seq)!;
      if (o.tries == 1) _sample(now - o.sentAt);
      acked++;
    }
    var highest = next;
    for (var i = 0; i < 64; i++) {
      if ((map >> i) & 1 == 0) continue;
      final seq = next + 1 + i;
      highest = seq;
      final o = _inFlight.remove(seq);
      if (o != null) {
        if (o.tries == 1) _sample(now - o.sentAt);
        acked++;
      }
    }
    var resent = false;
    for (final e in _inFlight.entries) {
      if (e.key + 3 > highest) break;
      if (now - e.value.sentAt < _srtt) continue;
      e.value.sentAt = now;
      e.value.tries++;
      _raw(e.value.packet);
      resent = true;
    }
    if (resent) _cut(timeout: false);
    for (var i = 0; i < acked; i++) {
      _cwnd = min(_cwnd < _ssthresh ? _cwnd + 1 : _cwnd + 1 / _cwnd, 2048);
    }
    _pump();
  }

  void _sample(double rtt) {
    _rttvar = 0.75 * _rttvar + 0.25 * (_srtt - rtt).abs();
    _srtt = 0.875 * _srtt + 0.125 * rtt;
  }

  void _onPacket(Datagram d) {
    final p = d.data;
    if (p.length < 6 || p[0] != magic || ByteData.sublistView(p).getUint32(2) != connId) return;
    if (d.address != remote || d.port != remotePort) return;
    _lastHeard = _now;
    switch (p[1]) {
      case data when p.length >= 12:
        _onData(p);
      case ack when p.length >= 18:
        _onAck(p);
      case punch:
        final ok = Uint8List.fromList(p)
          ..[1] = punchOk
          ..[p.length - 1] = role;
        _raw(ok);
      case close:
        _shutdown();
    }
  }

  void _onData(Uint8List p) {
    final seq = ByteData.sublistView(p).getUint32(6);
    if (seq >= _expected && seq - _expected < 4096 && !_ooo.containsKey(seq)) {
      _ooo[seq] = (p[10], p[11], Uint8List.sublistView(p, 12));
    }
    while (true) {
      final seg = _ooo.remove(_expected);
      if (seg == null) break;
      _expected++;
      final (flags, kind, payload) = seg;
      if (flags & 1 != 0) {
        _assembly.clear();
        _assemblyKind = kind;
      }
      _assembly.add(payload);
      if (flags & 2 != 0) _messages.add((_assemblyKind, _assembly.takeBytes()));
    }
    var map = 0;
    for (var i = 0; i < 64; i++) {
      if (_ooo.containsKey(_expected + 1 + i)) map |= 1 << i;
    }
    final a = Uint8List(18);
    _header(a, ack);
    ByteData.sublistView(a)
      ..setUint32(6, _expected)
      ..setUint64(10, map);
    _raw(a);
  }

  void _header(Uint8List b, int type) {
    b[0] = magic;
    b[1] = type;
    ByteData.sublistView(b).setUint32(2, connId);
  }

  Uint8List _headerOnly(int type) {
    final b = Uint8List(6);
    _header(b, type);
    return b;
  }

  /// Tests only: share of outgoing packets to drop on purpose (simulates a lossy mobile link).
  static double testDropRate = 0;
  static final _testRandom = Random(42);

  void _raw(Uint8List p) {
    if (testDropRate > 0 && _testRandom.nextDouble() < testDropRate) {
      _lastSent = _now;
      return;
    }
    _port.send(p, remote, remotePort);
    _lastSent = _now;
  }

  void _shutdown() {
    if (_closed.isCompleted) return;
    _closed.complete();
    _timer.cancel();
    _port.onPacket = null;
    _port.close();
    _messages.close();
  }

  void dispose() {
    if (isClosed) return;
    _raw(_headerOnly(close));
    _shutdown();
  }

  // ------------------------------------------------------------ punching

  static Uint8List punchTag(List<int> authKey, int connId) =>
      Uint8List.fromList(hashes.Hmac(hashes.sha256, authKey).convert(utf8.encode('punch|$connId')).bytes.sublist(0, 8));

  static Uint8List punchPacket(int type, int connId, Uint8List tag, int role) {
    final p = Uint8List(15);
    p[0] = magic;
    p[1] = type;
    ByteData.sublistView(p).setUint32(2, connId);
    p.setRange(6, 14, tag);
    p[14] = role;
    return p;
  }

  /// Sends PUNCH to each of the other side's addresses every 100 ms until a valid PUNCH / PUNCH_OK comes back
  /// from it (that address is the hole), then returns a link on the same socket. Null after [timeout].
  /// [role] 0: this phone knocked (connecting to a PC, or sharing with a watching phone); 1: it answered (watching).
  static Future<UdpLink?> punchThrough(UdpPort port, List<(InternetAddress, int)> pcAddrs, int connId, Uint8List tag,
      {Duration timeout = const Duration(seconds: 15), int role = 0}) async {
    final done = Completer<(InternetAddress, int)?>();
    final packet = punchPacket(punch, connId, tag, role);
    port.onPacket = (d) {
      final p = d.data;
      if (done.isCompleted || p.length != 15 || p[0] != magic || (p[1] != punch && p[1] != punchOk) || p[14] != 1 - role) return;
      if (ByteData.sublistView(p).getUint32(2) != connId) return;
      for (var i = 0; i < 8; i++) {
        if (p[6 + i] != tag[i]) return;
      }
      port.send(punchPacket(punchOk, connId, tag, role), d.address, d.port);
      done.complete((d.address, d.port));
    };
    void fire() {
      for (final (a, p) in pcAddrs) {
        port.send(packet, a, p);
      }
    }

    fire();
    final timer = Timer.periodic(const Duration(milliseconds: 100), (_) => fire());
    final hole = await done.future.timeout(timeout, onTimeout: () => null);
    timer.cancel();
    port.onPacket = null;
    if (hole == null) return null;
    return UdpLink(port, hole.$1, hole.$2, connId, role: role);
  }

  // ------------------------------------------------------------ STUN

  /// Asks a STUN server which public address and port the router gave [socket]. Null if no answer.
  static Future<(InternetAddress, int)?> stun(UdpPort port) async {
    for (final (host, stunPort) in const [('stun.l.google.com', 19302), ('stun.cloudflare.com', 3478)]) {
      try {
        final addrs = await InternetAddress.lookup(host, type: InternetAddressType.IPv4).timeout(const Duration(seconds: 3));
        if (addrs.isEmpty) continue;
        final r = Random.secure();
        final tx = Uint8List.fromList(List.generate(12, (_) => r.nextInt(256)));
        final req = Uint8List(20);
        ByteData.sublistView(req)
          ..setUint16(0, 1)
          ..setUint32(4, 0x2112A442);
        req.setRange(8, 20, tx);
        final done = Completer<(InternetAddress, int)?>();
        port.onPacket = (d) {
          final ep = _parseStun(d.data, tx);
          if (ep != null && !done.isCompleted) done.complete(ep);
        };
        for (var i = 0; i < 3 && !done.isCompleted; i++) {
          port.send(req, addrs.first, stunPort);
          await Future.any([done.future, Future<void>.delayed(const Duration(milliseconds: 700))]);
        }
        port.onPacket = null;
        if (done.isCompleted) return await done.future;
      } catch (_) {}
    }
    return null;
  }

  static (InternetAddress, int)? _parseStun(Uint8List b, Uint8List tx) {
    if (b.length < 20) return null;
    final bd = ByteData.sublistView(b);
    if (bd.getUint16(0) != 0x0101) return null;
    for (var i = 0; i < 12; i++) {
      if (b[8 + i] != tx[i]) return null;
    }
    final len = bd.getUint16(2);
    var o = 20;
    while (o + 4 <= 20 + len && o + 4 <= b.length) {
      final type = bd.getUint16(o), alen = bd.getUint16(o + 2), v = o + 4;
      if ((type == 0x20 || type == 0x01) && alen >= 8 && b[v + 1] == 1) {
        var port = bd.getUint16(v + 2);
        final ip = Uint8List.fromList(b.sublist(v + 4, v + 8));
        if (type == 0x20) {
          port ^= 0x2112;
          ip[0] ^= 0x21;
          ip[1] ^= 0x12;
          ip[2] ^= 0xA4;
          ip[3] ^= 0x42;
        }
        return (InternetAddress.fromRawAddress(ip), port);
      }
      o = v + ((alen + 3) & ~3);
    }
    return null;
  }
}

class _Out {
  _Out(this.packet, this.sentAt);
  final Uint8List packet;
  double sentAt;
  int tries = 1;
}
