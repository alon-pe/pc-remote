import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';

import 'package:flutter_blue_plus/flutter_blue_plus.dart';
import 'package:web_socket_channel/io.dart';

import 'models.dart';
import 'secure_channel.dart';
import 'udp_link.dart';

/// A raw link to the PC. Messages are JSON objects; Wi-Fi also carries binary JPEG frames.
abstract class Transport {
  String get label;
  bool get supportsScreen;

  Stream<Map<String, dynamic>> get messages;
  Stream<Uint8List> get frames;

  /// Completes when the link drops.
  Future<void> get done;

  Future<void> send(Map<String, dynamic> msg);
  Future<void> close();

  /// Set right after the handshake: from then on everything is sealed (docs/PROTOCOL.md, protocol v2).
  SecureChannel? secure;
}

/// A link that can carry this phone's screen to the PC (Wi-Fi and internet; Bluetooth is too slow for video).
abstract class FrameSender {
  /// Sends one binary packet on the sealed frame stream ('E' ‖ 1 ‖ blob).
  void sendFrame(List<int> packet);
}

/// A link that can fall behind (Bluetooth): while [busy], mouse moves are merged into one instead of queued.
abstract class BusyTransport {
  bool get busy;
}

// ---------------------------------------------------------------- Wi-Fi

class WsTransport implements Transport, FrameSender {
  WsTransport._(this._channel, this.host, {this.internet = false}) {
    _channel.stream.listen(
      (data) {
        final sec = secure;
        if (data is String) {
          if (sec != null) return; // nothing travels in the clear after the handshake
          try {
            _messages.add(jsonDecode(data) as Map<String, dynamic>);
          } catch (_) {}
        } else if (data is List<int> && sec != null && data.length > 2 && data[0] == 0x45) {
          final bytes = data is Uint8List ? data : Uint8List.fromList(data);
          final stream = bytes[1];
          final blob = Uint8List.sublistView(bytes, 2);
          if (stream == SecureChannel.frameStream) {
            sec.openFrame(blob).then((f) => f != null ? _frames.add(f) : _checkBad(sec));
          } else {
            final pt = sec.open(stream, blob);
            if (pt == null) {
              _checkBad(sec);
              return;
            }
            try {
              _messages.add(jsonDecode(utf8.decode(pt)) as Map<String, dynamic>);
            } catch (_) {}
          }
        }
      },
      onDone: _finish,
      onError: (_) => _finish(),
      cancelOnError: true,
    );
  }

  final IOWebSocketChannel _channel;
  final String host;

  /// Reached over the internet (not the local network).
  final bool internet;
  @override
  SecureChannel? secure;

  void _checkBad(SecureChannel sec) {
    if (sec.tooManyBad) close();
  }
  final _messages = StreamController<Map<String, dynamic>>.broadcast();
  final _frames = StreamController<Uint8List>.broadcast();
  final _done = Completer<void>();

  /// Tries every address the PC has had at once (not one after another: an old network's address would make
  /// each try wait for its timeout) and keeps the first that answers.
  static Future<WsTransport> connect(List<String> hosts, int port) {
    if (hosts.isEmpty) return Future.error(const SocketException('No address to connect to'));
    return connectUrls([for (final h in hosts) 'ws://${h.contains(':') ? '[$h]' : h}:$port/ws'],
        connectTimeout: const Duration(seconds: 3), readyTimeout: const Duration(seconds: 4));
  }

  /// Tries all of these WebSocket addresses at once (from the PC's internet offer) and keeps the first that answers.
  static Future<WsTransport> connectUrls(List<String> urls,
      {Duration connectTimeout = const Duration(seconds: 6), Duration readyTimeout = const Duration(seconds: 7)}) {
    if (urls.isEmpty) return Future.error(const SocketException('The PC sent no address to connect to'));
    final done = Completer<WsTransport>();
    var pending = urls.length;
    Object? lastError;
    for (final u in urls) {
      () async {
        try {
          final uri = Uri.parse(u);
          final ch = IOWebSocketChannel.connect(uri, pingInterval: const Duration(seconds: 10), connectTimeout: connectTimeout);
          await ch.ready.timeout(readyTimeout);
          if (done.isCompleted) {
            ch.sink.close();
          } else {
            done.complete(WsTransport._(ch, uri.host, internet: !isLocalAddress(uri.host)));
          }
        } catch (e) {
          lastError = e;
        } finally {
          if (--pending == 0 && !done.isCompleted) done.completeError(lastError ?? const SocketException('No address answered'));
        }
      }();
    }
    return done.future;
  }

  /// Private (home / office network) address: 10.x, 172.16-31.x, 192.168.x, link-local, IPv6 ULA / link-local.
  static bool isLocalAddress(String host) {
    final ip = InternetAddress.tryParse(host);
    if (ip == null) return false;
    final b = ip.rawAddress;
    if (ip.type == InternetAddressType.IPv4) {
      return b[0] == 10 || (b[0] == 172 && (b[1] & 0xF0) == 16) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || ip.isLoopback;
    }
    return ip.isLinkLocal || ip.isLoopback || (b[0] & 0xFE) == 0xFC;
  }

  void _finish() {
    if (!_done.isCompleted) _done.complete();
  }

  @override
  String get label => internet ? 'Internet' : 'Wi-Fi';
  @override
  bool get supportsScreen => true;
  @override
  Stream<Map<String, dynamic>> get messages => _messages.stream;
  @override
  Stream<Uint8List> get frames => _frames.stream;
  @override
  Future<void> get done => _done.future;

  @override
  Future<void> send(Map<String, dynamic> msg) async {
    if (_done.isCompleted) return;
    final sec = secure;
    if (sec == null) {
      _channel.sink.add(jsonEncode(msg)); // only "hi"
      return;
    }
    final blob = sec.seal(SecureChannel.jsonStream, utf8.encode(jsonEncode(msg)));
    _channel.sink.add(Uint8List.fromList([0x45, SecureChannel.jsonStream, ...blob]));
  }

  Future<void> _frameOut = Future.value();

  @override
  void sendFrame(List<int> packet) {
    final sec = secure;
    if (_done.isCompleted || sec == null) return;
    final sealing = sec.sealFrame(packet); // hardware AES; sent in order
    _frameOut = _frameOut.then((_) => sealing).then((blob) {
      if (_done.isCompleted) return;
      _channel.sink.add(Uint8List(blob.length + 2)
        ..[0] = 0x45
        ..[1] = SecureChannel.frameStream
        ..setRange(2, blob.length + 2, blob));
    }, onError: (_) {});
  }

  @override
  Future<void> close() async {
    await _channel.sink.close();
    _finish();
  }
}

// ------------------------------------------------------------ Internet (UDP hole)

/// The PC over a punched UDP hole (see [UdpLink]); carries exactly what the Wi-Fi WebSocket does:
/// kind 0 = text (the plaintext handshake), kind 1 = 'E' ‖ stream ‖ sealed blob.
class UdpTransport implements Transport, FrameSender {
  UdpTransport(this._link) {
    _link.messages.listen((m) {
      final (kind, bytes) = m;
      final sec = secure;
      if (kind == 0) {
        if (sec != null) return;
        try {
          _messages.add(jsonDecode(utf8.decode(bytes)) as Map<String, dynamic>);
        } catch (_) {}
      } else if (sec != null && bytes.length > 2 && bytes[0] == 0x45) {
        final stream = bytes[1];
        final blob = Uint8List.sublistView(bytes, 2);
        if (stream == SecureChannel.frameStream) {
          sec.openFrame(blob).then((f) => f != null ? _frames.add(f) : (sec.tooManyBad ? close() : null));
        } else {
          final pt = sec.open(stream, blob);
          if (pt == null) {
            if (sec.tooManyBad) close();
            return;
          }
          try {
            _messages.add(jsonDecode(utf8.decode(pt)) as Map<String, dynamic>);
          } catch (_) {}
        }
      }
    });
    _link.closed.then((_) {
      if (!_done.isCompleted) _done.complete();
    });
  }

  final UdpLink _link;
  final _messages = StreamController<Map<String, dynamic>>.broadcast();
  final _frames = StreamController<Uint8List>.broadcast();
  final _done = Completer<void>();
  @override
  SecureChannel? secure;

  String get host => _link.remote.address;

  @override
  String get label => 'Internet';
  @override
  bool get supportsScreen => true;
  @override
  Stream<Map<String, dynamic>> get messages => _messages.stream;
  @override
  Stream<Uint8List> get frames => _frames.stream;
  @override
  Future<void> get done => _done.future;

  @override
  Future<void> send(Map<String, dynamic> msg) async {
    if (_done.isCompleted) return;
    final sec = secure;
    if (sec == null) {
      _link.send(0, utf8.encode(jsonEncode(msg))); // only "hi"
      return;
    }
    final blob = sec.seal(SecureChannel.jsonStream, utf8.encode(jsonEncode(msg)));
    _link.send(1, [0x45, SecureChannel.jsonStream, ...blob]);
  }

  Future<void> _frameOut = Future.value();

  @override
  void sendFrame(List<int> packet) {
    final sec = secure;
    if (_done.isCompleted || sec == null) return;
    final sealing = sec.sealFrame(packet); // hardware AES; sent in order
    _frameOut = _frameOut.then((_) => sealing).then((blob) {
      if (_done.isCompleted) return;
      _link.send(1, Uint8List(blob.length + 2)
        ..[0] = 0x45
        ..[1] = SecureChannel.frameStream
        ..setRange(2, blob.length + 2, blob));
    }, onError: (_) {});
  }

  @override
  Future<void> close() async {
    _link.dispose();
    if (!_done.isCompleted) _done.complete();
  }
}

// ------------------------------------------------------------ Bluetooth

class BleTransport implements Transport, BusyTransport {
  BleTransport._(this._device, this._rx);

  final BluetoothDevice _device;
  final BluetoothCharacteristic _rx;
  final _messages = StreamController<Map<String, dynamic>>.broadcast();
  final _done = Completer<void>();
  final _subs = <StreamSubscription>[];
  final _incoming = <int>[];
  Future<void> _writeQueue = Future.value();
  int _pending = 0;

  /// Messages waiting to be written: the phone's Bluetooth send buffer is full or still going.
  @override
  bool get busy => _pending > 0;

  @override
  SecureChannel? secure;

  // Screen frames arrive split across many small notifications; each rebuilt one is a sealed blob.
  final _frames = StreamController<Uint8List>.broadcast();
  bool _hasFrames = false;
  late final _assembler = FrameAssembler((blob) async {
    final sec = secure;
    if (sec == null) return;
    final f = await sec.openFrame(blob);
    if (f != null) _frames.add(f);
  });

  /// The PC as Bluetooth sees it: its adapter name and address (Android) or id (iOS).
  String get deviceName => _device.platformName;
  String get deviceId => _device.remoteId.str;

  /// Negotiated Bluetooth packet size.
  int get mtu => _device.mtuNow;

  /// Diagnostics: picture bytes received over Bluetooth, and complete pictures rebuilt from them.
  int frameBytesReceived = 0;
  int get framesReceived => _assembler.frames;

  void _onFrameBytes(List<int> bytes) {
    frameBytesReceived += bytes.length;
    _assembler.add(bytes);
  }

  void _onBytes(List<int> bytes) {
    for (final b in bytes) {
      if (b == 0x0A) {
        try {
          var m = jsonDecode(utf8.decode(_incoming)) as Map<String, dynamic>;
          final sec = secure;
          if (sec != null) {
            // After the handshake every line is {"e":"<b64 sealed blob>"}.
            final pt = m['e'] is String ? sec.open(SecureChannel.jsonStream, base64.decode(m['e'] as String)) : null;
            if (pt == null) {
              if (sec.tooManyBad) close();
              _incoming.clear();
              continue;
            }
            m = jsonDecode(utf8.decode(pt)) as Map<String, dynamic>;
          }
          _messages.add(m);
        } catch (_) {}
        _incoming.clear();
      } else {
        _incoming.add(b);
      }
    }
  }

  static Future<BleTransport> connect(String remoteId) async {
    final device = BluetoothDevice.fromId(remoteId);
    await device.connect(timeout: const Duration(seconds: 12), autoConnect: false);
    try {
      // Android asks for the largest packet size (512) by itself when connecting; we report what was
      // actually agreed to the PC (see [mtu]) so it never sends bigger pieces than this phone accepts.
      var services = await device.discoverServices();
      var svc = services.firstWhere((s) => s.uuid == Guid(Proto.bleService),
          orElse: () => throw StateError('This device is not running PC Remote'));
      // Android remembers a device's Bluetooth layout. After a PC Remote update it may still have the old one
      // (without the screen-picture channel): clear it and look again.
      if (Platform.isAndroid && !svc.characteristics.any((c) => c.uuid == Guid(Proto.bleFrames))) {
        try {
          await device.clearGattCache();
          services = await device.discoverServices();
          svc = services.firstWhere((s) => s.uuid == Guid(Proto.bleService));
        } catch (_) {}
      }
      final rx = svc.characteristics.firstWhere((c) => c.uuid == Guid(Proto.bleRx));
      final tx = svc.characteristics.firstWhere((c) => c.uuid == Guid(Proto.bleTx));
      final frames = svc.characteristics.where((c) => c.uuid == Guid(Proto.bleFrames)).firstOrNull;

      final t = BleTransport._(device, rx);
      t._subs.add(tx.onValueReceived.listen(t._onBytes));
      device.cancelWhenDisconnected(t._subs.last);
      if (frames != null) {
        t._hasFrames = true;
        t._subs.add(frames.onValueReceived.listen(t._onFrameBytes));
        device.cancelWhenDisconnected(t._subs.last);
      }
      t._subs.add(device.connectionState.listen((s) {
        if (s == BluetoothConnectionState.disconnected) t._finish();
      }));
      await tx.setNotifyValue(true);
      if (frames != null) await frames.setNotifyValue(true);
      if (Platform.isAndroid) {
        // Shortest connection interval = the most data per second (matters for screen view).
        try {
          await device.requestConnectionPriority(connectionPriorityRequest: ConnectionPriority.high);
        } catch (_) {}
        // Twice the radio speed (Bluetooth 5 "2M PHY") when both the phone and the PC support it;
        // otherwise the connection simply stays at the normal speed.
        try {
          await device.setPreferredPhy(txPhy: Phy.le2m.mask, rxPhy: Phy.le2m.mask, option: PhyCoding.noPreferred);
        } catch (_) {}
      }
      return t;
    } catch (_) {
      await device.disconnect();
      rethrow;
    }
  }

  /// Scans for PC Remote PCs nearby and returns the Bluetooth id of the one whose PC id is [pcId].
  /// (Phones can't learn a PC's Bluetooth address from a QR code — iOS hides real addresses — so we
  /// ask each candidate for its id via the INFO characteristic.)
  static Future<String?> findPc(String pcId, {Duration timeout = const Duration(seconds: 12)}) async {
    final tried = <String>{};
    final deadline = DateTime.now().add(timeout);
    await FlutterBluePlus.startScan(withServices: [Guid(Proto.bleService)], timeout: timeout);
    try {
      while (DateTime.now().isBefore(deadline)) {
        final candidates = FlutterBluePlus.lastScanResults
            .map((r) => r.device)
            .where((d) => !tried.contains(d.remoteId.str))
            .toList();
        if (candidates.isEmpty) {
          await Future<void>.delayed(const Duration(milliseconds: 300));
          continue;
        }
        for (final d in candidates) {
          tried.add(d.remoteId.str);
          if (await _readPcId(d) == pcId) return d.remoteId.str;
        }
      }
    } finally {
      await FlutterBluePlus.stopScan();
    }
    return null;
  }

  static Future<String?> _readPcId(BluetoothDevice d) async {
    try {
      await d.connect(timeout: const Duration(seconds: 8), autoConnect: false);
      final services = await d.discoverServices();
      final svc = services.where((s) => s.uuid == Guid(Proto.bleService)).firstOrNull;
      final info = svc?.characteristics.where((c) => c.uuid == Guid(Proto.bleInfo)).firstOrNull;
      if (info == null) return null;
      final j = jsonDecode(utf8.decode(await info.read())) as Map<String, dynamic>;
      return j['id'] as String?;
    } catch (_) {
      return null;
    } finally {
      try {
        await d.disconnect();
      } catch (_) {}
    }
  }

  void _finish() {
    if (_done.isCompleted) return;
    _done.complete();
    for (final s in _subs) {
      s.cancel();
    }
  }

  @override
  String get label => 'Bluetooth';
  @override
  bool get supportsScreen => _hasFrames;
  @override
  Stream<Map<String, dynamic>> get messages => _messages.stream;
  @override
  Stream<Uint8List> get frames => _frames.stream;
  @override
  Future<void> get done => _done.future;

  @override
  Future<void> send(Map<String, dynamic> msg) {
    if (_done.isCompleted) return Future.value();
    final sec = secure;
    final line = sec == null
        ? jsonEncode(msg)
        : jsonEncode({'e': base64.encode(sec.seal(SecureChannel.jsonStream, utf8.encode(jsonEncode(msg))))});
    final payload = utf8.encode('$line\n');
    final chunk = (_device.mtuNow - 3).clamp(20, 512);
    // Writes are queued so long messages (typed text) arrive in order.
    _pending++;
    _writeQueue = _writeQueue.then((_) async {
      try {
        for (var i = 0; i < payload.length; i += chunk) {
          final end = (i + chunk).clamp(0, payload.length);
          // No per-write confirmation round trip: the Bluetooth link layer still delivers in order, and clicks
          // and keys reach the PC sooner. When Android's send buffer is full a write fails or hangs: retry a few
          // times with a short wait (never block every later message for 15 s).
          if (!await _writeChunk(payload.sublist(i, end))) {
            await _writeChunk(const [10]); // end the broken line so the next message starts clean
            // A full send buffer (screen pictures coming in, fast mouse moves going out) clears in a moment and
            // a lost message is harmless: give up on the link only when nothing has gone through for a while.
            _failingSince ??= DateTime.now();
            if (DateTime.now().difference(_failingSince!) > const Duration(seconds: 8)) close();
            return;
          }
        }
        _failingSince = null;
      } finally {
        _pending--;
      }
    });
    return _writeQueue;
  }

  DateTime? _failingSince;

  Future<bool> _writeChunk(List<int> bytes) async {
    for (var attempt = 0; attempt < 4; attempt++) {
      try {
        await _rx.write(bytes, withoutResponse: true, timeout: 2);
        return true;
      } catch (_) {
        await Future<void>.delayed(Duration(milliseconds: 40 * (attempt + 1)));
      }
    }
    return false;
  }

  @override
  Future<void> close() async {
    _finish();
    await _device.disconnect();
  }
}

/// Rebuilds screen frames sent over Bluetooth. Each frame starts a fresh notification with
/// "PRF1" + 4-byte big-endian length, followed by the JPEG split across as many notifications as needed.
/// If a piece is ever lost, the next "PRF1" starts over cleanly instead of corrupting every later frame.
class FrameAssembler {
  FrameAssembler(this.onFrame);
  final void Function(Uint8List frame) onFrame;

  static const _magic = [0x50, 0x52, 0x46, 0x31]; // "PRF1"
  BytesBuilder? _frame;
  int _frameLen = 0;
  int frames = 0;

  /// [bytes] is one whole notification.
  void add(List<int> bytes) {
    var i = 0;
    if (bytes.length >= 8 && bytes[0] == _magic[0] && bytes[1] == _magic[1] && bytes[2] == _magic[2] && bytes[3] == _magic[3]) {
      final len = (bytes[4] << 24) | (bytes[5] << 16) | (bytes[6] << 8) | bytes[7];
      if (len > 0 && len <= 4 * 1024 * 1024) {
        _frame = BytesBuilder(copy: false); // a new frame; drops any unfinished one
        _frameLen = len;
        i = 8;
      }
    }
    final f = _frame;
    if (f == null) return; // mid-frame piece with no start seen: wait for the next marker
    final take = (_frameLen - f.length).clamp(0, bytes.length - i);
    f.add(bytes.sublist(i, i + take));
    if (f.length >= _frameLen) {
      frames++;
      _frame = null;
      onFrame(f.takeBytes());
    }
  }
}
