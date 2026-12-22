import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:math';
import 'dart:typed_data';

import 'links.dart';
import 'remote_link.dart';
import 'secure_channel.dart';
import 'udp_link.dart';

/// Watch a phone (phone to phone, same Wi-Fi or over the internet): this phone waits for one other phone to share
/// its screen with it.
///
/// It plays the PC's part, so the sharing phone uses its usual code / connect / share steps unchanged:
///   - a WebSocket listener on all of this phone's addresses (a free port);
///   - [link]: a Connect link with this phone's Wi-Fi addresses, `share=1` and `peer=phone`, a key fingerprint
///     (`fp`, pinned by the sharing phone), a one-time token (`tk`, required in its `auth`) and an internet link key
///     (`rk`). The code hands the link over sealed, so only the phone that typed the code gets it;
///   - over the internet the sharing phone knocks on the meeting point with `rk`, exactly as it does for a PC
///     (docs/PROTOCOL.md "Internet access"); this phone answers with its addresses (IPv6, Wi-Fi) and opens a UDP
///     hole to the sharing phone. Whichever way connects first is used;
///   - the handshake as the PC does it (docs/PROTOCOL.md "Encryption (protocol v2)"): `hi` → `challenge` signed with
///     a key made for this session → `auth` (sealed) → `welcome`;
///   - then the View phone messages: {t: "pv", on, w, h}, {t: "pvstate", paused, why}, frames on the sealed frame
///     stream ('V' ‖ flags ‖ w u16 ‖ h u16 ‖ Annex-B), each confirmed with {t: "pvack"} ([ack]).
/// One phone only; the token works once. Nothing is accepted before [start].
class PeerHost {
  PeerHost({required this.myName, required this.myId});

  final String myName, myId;
  final IdentityKey _identity = IdentityKey.generate();
  final String _token = _randomToken();
  final String _linkKey = _randomLinkKey();

  HttpServer? _server;
  _Wire? _wire; // the signed-in phone's connection
  SecureChannel? _sec;
  final _waiting = <_Wire>{}; // connections still signing in (the sharing phone may try several ways at once)
  final _ports = <UdpPort>{}; // UDP sockets opened for hole punching that haven't connected yet
  bool _used = false, _closed = false;
  Future<void> _frames = Future.value();
  List<String> addresses = [];

  /// This phone's internet addresses (IPv6) at [start].
  List<String> internetAddresses = [];

  /// Name of the phone that's sharing (from its `auth`).
  String? peerName;

  /// The connection is over the internet (not this Wi-Fi), once a phone signed in.
  bool viaInternet = false;

  /// The sharing phone started showing ({pv, on: true}), with its picture size.
  void Function(int w, int h)? onStart;

  /// One video packet ('V' ‖ …). Call [ack] once it's handled.
  void Function(Uint8List packet)? onFrame;

  /// {pvstate}: paused (with why) or showing again.
  void Function(bool paused, String? why)? onState;

  /// The sharing phone stopped or the connection ended (why, for the screen).
  void Function(String why)? onEnd;

  /// A phone connected and signed in (before it starts showing).
  void Function(String name)? onJoined;

  static String _randomToken() {
    final r = Random.secure();
    return base64Url.encode(List.generate(18, (_) => r.nextInt(256))).replaceAll('=', '');
  }

  static String _randomLinkKey() {
    final r = Random.secure();
    return base64Url.encode(List.generate(32, (_) => r.nextInt(256))).replaceAll('=', '');
  }

  /// This phone's addresses on the local network (Wi-Fi / hotspot), best first.
  static Future<List<String>> localAddresses() async {
    final out = <String>[];
    try {
      for (final ni in await NetworkInterface.list(type: InternetAddressType.IPv4)) {
        final name = ni.name.toLowerCase();
        if (_mobileData(name)) continue;
        for (final a in ni.addresses) {
          if (!a.isLoopback && _isPrivate(a)) {
            name.startsWith('wlan') ? out.insert(0, a.address) : out.add(a.address);
          }
        }
      }
    } catch (_) {}
    return out;
  }

  /// This phone's public IPv6 addresses (Wi-Fi and mobile data), which another phone may reach directly.
  static Future<List<String>> ipv6Addresses() async {
    final out = <String>[];
    try {
      for (final ni in await NetworkInterface.list(type: InternetAddressType.IPv6)) {
        for (final a in ni.addresses) {
          final b = a.rawAddress;
          // Global unicast only (2000::/3): not loopback, link-local (fe80::) or unique-local (fc00::/7).
          if (b.length == 16 && (b[0] & 0xE0) == 0x20 && !out.contains(a.address)) out.add(a.address);
        }
      }
    } catch (_) {}
    return out;
  }

  static bool _mobileData(String name) =>
      name.startsWith('rmnet') || name.startsWith('ccmni') || name.startsWith('v4-') || name.startsWith('dummy');

  static bool _isPrivate(InternetAddress a) {
    final b = a.rawAddress;
    return b[0] == 10 || (b[0] == 172 && (b[1] & 0xF0) == 16) || (b[0] == 192 && b[1] == 168);
  }

  /// Starts listening. [bindTo]/[addressesOverride]/[ipv6Override] are for tests (loopback).
  Future<void> start({InternetAddress? bindTo, List<String>? addressesOverride, List<String>? ipv6Override}) async {
    addresses = addressesOverride ?? await localAddresses();
    internetAddresses = ipv6Override ?? await ipv6Addresses();
    HttpServer server;
    if (bindTo != null) {
      server = await HttpServer.bind(bindTo, 0);
    } else {
      try {
        server = await HttpServer.bind(InternetAddress.anyIPv6, 0); // IPv6 and IPv4 (v6Only is off)
      } catch (_) {
        server = await HttpServer.bind(InternetAddress.anyIPv4, 0);
        internetAddresses = [];
      }
    }
    _server = server;
    server.listen((req) async {
      if (_closed || _used || req.uri.path != '/ws' || !WebSocketTransformer.isUpgradeRequest(req)) {
        req.response.statusCode = HttpStatus.forbidden;
        await req.response.close();
        return;
      }
      final ws = await WebSocketTransformer.upgrade(req);
      if (_closed || _used) {
        await ws.close();
        return;
      }
      _serve(_WsWire(ws, internet: !_isLocal(req.connectionInfo?.remoteAddress)));
    }, onError: (_) {});
  }

  static bool _isLocal(InternetAddress? a) {
    if (a == null) return true;
    if (a.isLoopback || a.isLinkLocal) return true;
    if (a.type == InternetAddressType.IPv6) {
      final b = a.rawAddress;
      // An IPv4 address seen through the IPv6 socket (::ffff:a.b.c.d).
      final mapped = b.sublist(0, 10).every((x) => x == 0) && b[10] == 0xFF && b[11] == 0xFF;
      if (mapped) return _isPrivate(InternetAddress.fromRawAddress(Uint8List.fromList(b.sublist(12))));
      return (b[0] & 0xFE) == 0xFC; // unique-local
    }
    return _isPrivate(a);
  }

  int get port => _server?.port ?? 0;

  /// The Connect link the code gives the sharing phone.
  String get link {
    final q = <String, String>{
      'n': myName,
      'id': myId,
      'fp': _identity.fingerprint,
      'tk': _token,
      'via': 'wifi',
      if (addresses.isNotEmpty) 'h': addresses.take(4).map(Links.packAddress).join(','),
      if (addresses.isNotEmpty) 'p': '$port',
      'rk': _linkKey,
      'share': '1',
      'peer': 'phone',
    };
    return 'pcremote://connect?${Uri(queryParameters: q).query}';
  }

  // ------------------------------------------------------------ internet

  /// Answers the sharing phone's knocks on the meeting point (it knocks when this phone isn't on its Wi-Fi) until a
  /// phone signs in, [stop] completes or [lifetime] passes. Like the PC (Services/Remote/RemoteAccess.cs).
  Future<void> answerKnocks({required Future<void> stop, Duration lifetime = const Duration(minutes: 15)}) async {
    final rdv = RemoteLink(_linkKey);
    final url = '${rdv.meetingPoint}/${rdv.topic}';
    var since = '${DateTime.now().millisecondsSinceEpoch ~/ 1000 - 5}';
    var stopped = false;
    stop.then((_) => stopped = true);
    final end = DateTime.now().add(lifetime);
    final http = HttpClient()..connectionTimeout = const Duration(seconds: 8);
    final answered = <String>{};
    try {
      while (!stopped && !_closed && !_used && DateTime.now().isBefore(end)) {
        String text;
        try {
          final g = await http.getUrl(Uri.parse('$url/json?poll=1&since=$since'));
          text = await (await g.close().timeout(const Duration(seconds: 8))).transform(utf8.decoder).join();
        } catch (_) {
          await Future<void>.delayed(const Duration(seconds: 2));
          continue;
        }
        for (final line in const LineSplitter().convert(text)) {
          Map<String, dynamic> evt;
          try {
            evt = jsonDecode(line) as Map<String, dynamic>;
          } catch (_) {
            continue;
          }
          since = evt['id'] as String? ?? since;
          if (evt['event'] != 'message') continue;
          final knock = rdv.open(evt['message'] as String? ?? '');
          if (knock == null || knock['t'] != 'knock' || stopped || _used) continue; // our own offers come back too
          final id = knock['id'];
          if (id is! String || !answered.add(id)) continue;
          final offer = await answerKnock(knock);
          if (offer == null) continue;
          try {
            final req = await http.postUrl(Uri.parse(url));
            req.write(rdv.seal(offer));
            await (await req.close().timeout(const Duration(seconds: 10))).drain<void>();
          } catch (_) {}
        }
        if (!stopped) await Future<void>.delayed(const Duration(milliseconds: 1200));
      }
    } finally {
      http.close(force: true);
    }
  }

  /// The offer for one knock ({t: "knock", id, ts, udp?, cid?}): where this phone can be reached, and, when the
  /// knock has UDP addresses, a UDP socket of its own that starts punching towards them. Null for an old knock.
  /// [stun]: false in tests (no internet there).
  Future<Map<String, dynamic>?> answerKnock(Map<String, dynamic> knock, {bool stun = true}) async {
    final ts = knock['ts'] is num ? (knock['ts'] as num).toInt() : 0;
    if ((DateTime.now().millisecondsSinceEpoch ~/ 1000 - ts).abs() > 120 || _closed || _used) return null;
    final offer = <String, dynamic>{
      't': 'offer',
      're': knock['id'],
      'ts': DateTime.now().millisecondsSinceEpoch ~/ 1000,
      'addrs': [
        for (final a in internetAddresses.take(3)) 'ws://[$a]:$port/ws',
        for (final a in addresses.take(3)) 'ws://$a:$port/ws',
      ],
    };
    final cid = knock['cid'];
    final theirs = <(InternetAddress, int)>[];
    for (final s in (knock['udp'] is List ? knock['udp'] as List : const []).whereType<String>()) {
      final i = s.lastIndexOf(':');
      final ip = i > 0 ? InternetAddress.tryParse(s.substring(0, i)) : null;
      final p = i > 0 ? int.tryParse(s.substring(i + 1)) : null;
      if (ip != null && ip.type == InternetAddressType.IPv4 && p != null && theirs.length < 6) theirs.add((ip, p));
    }
    if (cid is int && theirs.isNotEmpty) {
      try {
        final udp = await UdpPort.bind();
        _ports.add(udp);
        final mine = <String>[];
        final mapped = stun ? await UdpLink.stun(udp) : null;
        if (mapped != null) mine.add('${mapped.$1.address}:${mapped.$2}');
        for (final a in addresses) {
          if (mine.length < 5) mine.add('$a:${udp.port}');
        }
        if (!stun) mine.add('127.0.0.1:${udp.port}');
        offer['udp'] = mine;
        offer['cid'] = cid;
        final tag = UdpLink.punchTag(RemoteLink(_linkKey).authKey, cid);
        UdpLink.punchThrough(udp, theirs, cid, tag, timeout: const Duration(seconds: 20), role: 1).then((link) {
          _ports.remove(udp);
          if (link == null || _closed || _used) {
            link?.dispose();
            if (link == null) udp.close();
            return;
          }
          _serve(_UdpWire(link));
        });
      } catch (_) {}
    }
    return offer;
  }

  // ------------------------------------------------------------ one connection

  void _serve(_Wire wire) {
    _waiting.add(wire);
    EphemeralKey? eph;
    SecureChannel? sec;
    var signedIn = false;
    final hello = Timer(const Duration(seconds: 15), () {
      if (!signedIn) _drop(wire);
    });
    wire.listen((data) {
      if (data is String) {
        if (sec != null || eph != null) return _drop(wire); // only one "hi", in the clear
        Map<String, dynamic> m;
        try {
          m = jsonDecode(data) as Map<String, dynamic>;
        } catch (_) {
          return _drop(wire);
        }
        final theirs = m['epk'];
        if (m['t'] != 'hi' || theirs is! String || _used) return _drop(wire);
        Uint8List phoneEpk;
        try {
          phoneEpk = base64.decode(theirs);
        } catch (_) {
          return _drop(wire);
        }
        if (phoneEpk.length != 65 || phoneEpk[0] != 4) return _drop(wire);
        final mine = eph = EphemeralKey.generate();
        final myEpk = base64.encode(mine.publicRaw);
        final nonce = base64.encode(List.generate(16, (_) => Random.secure().nextInt(256)));
        wire.sendText(jsonEncode({
          't': 'challenge',
          'v': 2,
          'id': myId,
          'name': myName,
          'pw': true, // the sharing phone answers with its token (tk)
          'nonce': nonce,
          'epk': myEpk,
          'idk': base64.encode(_identity.spki),
          'hsig': base64.encode(_identity.sign('pcremote-hs|$theirs|$myEpk')),
        }));
        final (up, down) = SecureChannel.deriveKeys(mine.agree(phoneEpk), phoneEpk, mine.publicRaw);
        sec = SecureChannel.pc(up, down);
        return;
      }
      final s = sec;
      if (data is! Uint8List || s == null || data.length < 3 || data[0] != 0x45) return;
      final stream = data[1];
      if (stream == SecureChannel.frameStream) {
        if (!signedIn) return;
        // Pictures: the phone's hardware AES (the pure-Dart one is too slow for video), one after another so
        // they stay in order.
        final blob = Uint8List.sublistView(data, 2);
        _frames = _frames.then((_) => s.openFrame(blob)).then((pt) {
          if (pt == null) {
            if (s.tooManyBad) _drop(wire);
          } else if (pt.isNotEmpty && pt[0] == 0x56 && !_closed) {
            onFrame?.call(pt);
          }
        });
        return;
      }
      final pt = s.open(stream, Uint8List.sublistView(data, 2));
      if (pt == null) {
        if (s.tooManyBad) _drop(wire);
        return;
      }
      Map<String, dynamic> m;
      try {
        m = jsonDecode(utf8.decode(pt)) as Map<String, dynamic>;
      } catch (_) {
        return;
      }
      if (!signedIn) {
        if (m['t'] != 'auth' || !_sameToken(m['tk']) || _used) {
          // code "busy": the sharing phone shows the reason (no password to ask for here).
          _sendOn(wire, s, {'t': 'denied', 'code': 'busy', 'reason': 'This code was for another phone, or it was used already. Make a new one.'});
          return _drop(wire);
        }
        signedIn = true;
        _used = true;
        hello.cancel();
        _wire = wire;
        _sec = s;
        viaInternet = wire.internet;
        _waiting.remove(wire);
        for (final other in _waiting.toList()) {
          _drop(other); // the other ways the sharing phone tried
        }
        for (final p in _ports.toList()) {
          p.close();
        }
        _ports.clear();
        final dev = '${m['dev'] ?? 'Phone'}';
        peerName = dev.length > 40 ? dev.substring(0, 40) : dev;
        _send({'t': 'welcome', 'screen': false, 'extra': false, 'you': peerName, 'keys': <String>[]});
        onJoined?.call(peerName!);
        return;
      }
      _onMessage(m);
    }, onDone: () {
      hello.cancel();
      _waiting.remove(wire);
      if (identical(wire, _wire)) _ended('The connection to ${peerName ?? 'the phone'} ended.');
    });
  }

  bool _sameToken(Object? tk) {
    if (tk is! String || tk.length != _token.length) return false;
    var diff = 0;
    for (var i = 0; i < tk.length; i++) {
      diff |= tk.codeUnitAt(i) ^ _token.codeUnitAt(i);
    }
    return diff == 0;
  }

  void _onMessage(Map<String, dynamic> m) {
    switch (m['t']) {
      case 'pv':
        if (m['on'] == true) {
          final w = m['w'], h = m['h'];
          onStart?.call(w is num ? w.toInt() : 0, h is num ? h.toInt() : 0);
        } else {
          _ended('${peerName ?? 'The phone'} stopped sharing its screen.');
        }
      case 'pvstate':
        onState?.call(m['paused'] == true, m['why'] as String?);
      case 'ping':
        _send({'t': 'pong'});
      case 'bye':
        _ended('${peerName ?? 'The phone'} disconnected.');
    }
  }

  /// One video packet handled: the sharing phone may send the next.
  void ack() => _send({'t': 'pvack'});

  void _send(Map<String, dynamic> msg) {
    final wire = _wire, sec = _sec;
    if (wire == null || sec == null || _closed) return;
    _sendOn(wire, sec, msg);
  }

  static void _sendOn(_Wire wire, SecureChannel sec, Map<String, dynamic> msg) {
    final blob = sec.seal(SecureChannel.jsonStream, utf8.encode(jsonEncode(msg)));
    wire.sendBinary(Uint8List.fromList([0x45, SecureChannel.jsonStream, ...blob]));
  }

  void _drop(_Wire wire) {
    _waiting.remove(wire);
    if (!identical(wire, _wire)) wire.close(); // a stranger, a wrong token, or a way the sharing phone didn't use
  }

  void _ended(String? why) {
    if (why == null || _closed) return;
    _closed = true;
    onEnd?.call(why);
    _shutDown();
  }

  void _shutDown() {
    _wire?.close();
    for (final w in _waiting.toList()) {
      w.close();
    }
    _waiting.clear();
    for (final p in _ports) {
      p.close();
    }
    _ports.clear();
    _server?.close(force: true);
  }

  /// Stop watching: tells the sharing phone, then closes.
  Future<void> close() async {
    if (_closed) return;
    _send({'t': 'pv', 'on': false, 'reason': '$myName stopped watching.'});
    _closed = true;
    await Future<void>.delayed(const Duration(milliseconds: 150));
    _shutDown();
  }
}

/// One way the sharing phone reached this phone: a WebSocket (Wi-Fi or IPv6) or a punched UDP hole. Text is the
/// plaintext handshake; binary is 'E' ‖ stream ‖ sealed blob.
abstract class _Wire {
  bool get internet;
  void listen(void Function(Object data) onData, {required void Function() onDone});
  void sendText(String text);
  void sendBinary(Uint8List bytes);
  void close();
}

class _WsWire implements _Wire {
  _WsWire(this._ws, {required this.internet});

  final WebSocket _ws;
  @override
  final bool internet;

  @override
  void listen(void Function(Object data) onData, {required void Function() onDone}) {
    _ws.listen((d) {
      if (d is String) {
        onData(d);
      } else if (d is List<int>) {
        onData(d is Uint8List ? d : Uint8List.fromList(d));
      }
    }, onDone: onDone, onError: (_) {}, cancelOnError: true);
  }

  @override
  void sendText(String text) {
    try {
      _ws.add(text);
    } catch (_) {}
  }

  @override
  void sendBinary(Uint8List bytes) {
    try {
      _ws.add(bytes);
    } catch (_) {}
  }

  @override
  void close() => _ws.close();
}

class _UdpWire implements _Wire {
  _UdpWire(this._link);

  final UdpLink _link;
  @override
  bool get internet => true;

  @override
  void listen(void Function(Object data) onData, {required void Function() onDone}) {
    _link.messages.listen((m) {
      final (kind, bytes) = m;
      if (kind == 0) {
        try {
          onData(utf8.decode(bytes));
        } catch (_) {}
      } else {
        onData(bytes);
      }
    });
    _link.closed.then((_) => onDone());
  }

  @override
  void sendText(String text) => _link.send(0, utf8.encode(text));

  @override
  void sendBinary(Uint8List bytes) => _link.send(1, bytes);

  @override
  void close() => _link.dispose();
}
