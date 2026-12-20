import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:math';
import 'dart:typed_data';

import 'links.dart';
import 'secure_channel.dart';

/// Watch a phone (phone to phone, Wi-Fi): this phone waits for one other phone to share its screen with it.
///
/// It plays the PC's part, so the sharing phone uses its usual code / connect / share steps unchanged:
///   - a WebSocket listener on this phone's Wi-Fi address (a free port);
///   - [link]: a Connect link with that address, `share=1` and `peer=phone`, a key fingerprint (`fp`, pinned by the
///     sharing phone) and a one-time token (`tk`, required in its `auth`). The code hands the link over sealed, so
///     only the phone that typed the code gets it;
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

  HttpServer? _server;
  WebSocket? _ws;
  SecureChannel? _sec;
  bool _used = false, _closed = false;
  Future<void> _frames = Future.value();
  List<String> addresses = [];

  /// Name of the phone that's sharing (from its `auth`).
  String? peerName;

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

  /// This phone's addresses on the local network (Wi-Fi / hotspot), best first.
  static Future<List<String>> localAddresses() async {
    final out = <String>[];
    try {
      for (final ni in await NetworkInterface.list(type: InternetAddressType.IPv4)) {
        final name = ni.name.toLowerCase();
        if (name.startsWith('rmnet') || name.startsWith('ccmni') || name.startsWith('v4-') || name.startsWith('dummy')) continue;
        for (final a in ni.addresses) {
          if (!a.isLoopback && _isPrivate(a)) {
            name.startsWith('wlan') ? out.insert(0, a.address) : out.add(a.address);
          }
        }
      }
    } catch (_) {}
    return out;
  }

  static bool _isPrivate(InternetAddress a) {
    final b = a.rawAddress;
    return b[0] == 10 || (b[0] == 172 && (b[1] & 0xF0) == 16) || (b[0] == 192 && b[1] == 168);
  }

  /// Starts listening. [bindTo]/[addressesOverride] are for tests (loopback).
  Future<void> start({InternetAddress? bindTo, List<String>? addressesOverride}) async {
    addresses = addressesOverride ?? await localAddresses();
    final server = _server = await HttpServer.bind(bindTo ?? InternetAddress.anyIPv4, 0);
    server.listen((req) async {
      if (_closed || _ws != null || req.uri.path != '/ws' || !WebSocketTransformer.isUpgradeRequest(req)) {
        req.response.statusCode = HttpStatus.forbidden;
        await req.response.close();
        return;
      }
      final ws = await WebSocketTransformer.upgrade(req);
      if (_closed || _ws != null) {
        await ws.close();
        return;
      }
      _ws = ws;
      _serve(ws);
    }, onError: (_) {});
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
      'h': addresses.take(4).map(Links.packAddress).join(','),
      'p': '$port',
      'share': '1',
      'peer': 'phone',
    };
    return 'pcremote://connect?${Uri(queryParameters: q).query}';
  }

  void _serve(WebSocket ws) {
    EphemeralKey? eph;
    String? nonce;
    var signedIn = false;
    final hello = Timer(const Duration(seconds: 15), () {
      if (!signedIn) _drop(ws);
    });
    ws.listen((data) {
      final sec = _sec;
      if (data is String) {
        if (sec != null || eph != null) return _drop(ws); // only one "hi", in the clear
        Map<String, dynamic> m;
        try {
          m = jsonDecode(data) as Map<String, dynamic>;
        } catch (_) {
          return _drop(ws);
        }
        final theirs = m['epk'];
        if (m['t'] != 'hi' || theirs is! String || _used) return _drop(ws);
        Uint8List phoneEpk;
        try {
          phoneEpk = base64.decode(theirs);
        } catch (_) {
          return _drop(ws);
        }
        if (phoneEpk.length != 65 || phoneEpk[0] != 4) return _drop(ws);
        final mine = eph = EphemeralKey.generate();
        final myEpk = base64.encode(mine.publicRaw);
        nonce = base64.encode(List.generate(16, (_) => Random.secure().nextInt(256)));
        ws.add(jsonEncode({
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
        _sec = SecureChannel.pc(up, down);
        return;
      }
      if (data is! List<int> || sec == null || data.length < 3 || data[0] != 0x45) return;
      final bytes = data is Uint8List ? data : Uint8List.fromList(data);
      final stream = bytes[1];
      if (stream == SecureChannel.frameStream) {
        // Pictures: the phone's hardware AES (the pure-Dart one is too slow for video), one after another so
        // they stay in order.
        final blob = Uint8List.sublistView(bytes, 2);
        _frames = _frames.then((_) => sec.openFrame(blob)).then((pt) {
          if (pt == null) {
            if (sec.tooManyBad) _drop(ws);
          } else if (signedIn && pt.isNotEmpty && pt[0] == 0x56 && !_closed) {
            onFrame?.call(pt);
          }
        });
        return;
      }
      final pt = sec.open(stream, Uint8List.sublistView(bytes, 2));
      if (pt == null) {
        if (sec.tooManyBad) _drop(ws);
        return;
      }
      Map<String, dynamic> m;
      try {
        m = jsonDecode(utf8.decode(pt)) as Map<String, dynamic>;
      } catch (_) {
        return;
      }
      if (!signedIn) {
        if (m['t'] != 'auth' || !_sameToken(m['tk'])) {
          // code "busy": the sharing phone shows the reason (no password to ask for here).
          _send({'t': 'denied', 'code': 'busy', 'reason': 'This code was for another phone, or it was used already. Make a new one.'});
          return _drop(ws);
        }
        signedIn = true;
        _used = true;
        hello.cancel();
        final dev = '${m['dev'] ?? 'Phone'}';
        peerName = dev.length > 40 ? dev.substring(0, 40) : dev;
        _send({'t': 'welcome', 'screen': false, 'extra': false, 'you': peerName, 'keys': <String>[]});
        onJoined?.call(peerName!);
        return;
      }
      _onMessage(m);
    }, onDone: () {
      hello.cancel();
      _ended(signedIn ? 'The connection to ${peerName ?? 'the phone'} ended.' : null);
    }, onError: (_) {}, cancelOnError: true);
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
    final ws = _ws, sec = _sec;
    if (ws == null || sec == null || _closed) return;
    final blob = sec.seal(SecureChannel.jsonStream, utf8.encode(jsonEncode(msg)));
    try {
      ws.add(Uint8List.fromList([0x45, SecureChannel.jsonStream, ...blob]));
    } catch (_) {}
  }

  void _drop(WebSocket ws) {
    ws.close();
    if (identical(ws, _ws) && !_used) {
      // A stranger (or a wrong token): free the slot for the right phone.
      _ws = null;
      _sec = null;
    }
  }

  void _ended(String? why) {
    if (why == null || _closed) return;
    _closed = true;
    onEnd?.call(why);
    _ws?.close();
    _server?.close(force: true);
  }

  /// Stop watching: tells the sharing phone, then closes.
  Future<void> close() async {
    if (_closed) return;
    _send({'t': 'pv', 'on': false, 'reason': '$myName stopped watching.'});
    _closed = true;
    await Future<void>.delayed(const Duration(milliseconds: 150));
    await _ws?.close();
    await _server?.close(force: true);
  }
}
