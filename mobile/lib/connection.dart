import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:crypto/crypto.dart';
import 'package:device_info_plus/device_info_plus.dart';
import 'package:flutter/foundation.dart';

import 'models.dart';
import 'remote_link.dart';
import 'udp_link.dart';
import 'secure_channel.dart';
import 'storage.dart';
import 'transport.dart';
import 'unlock.dart';

enum ExtraState { off, starting, approve, on, error }

class PcWindow {
  PcWindow(this.handle, this.title, this.app, this.onThisPhone);
  final String handle, title, app;
  final bool onThisPhone;
}

/// The PC already has as many phones as it allows.
class PcBusy implements Exception {
  PcBusy(this.message);
  final String message;
  @override
  String toString() => message;
}

/// The PC refused an internet connection (link key outdated, or not allowed on the PC).
class RemoteRefused implements Exception {
  RemoteRefused(this.message);
  final String message;
  @override
  String toString() => message;
}

class PasswordRequired implements Exception {
  PasswordRequired({this.wrong = false});
  final bool wrong;
}

/// An authenticated session with one PC. Wraps the protocol in docs/PROTOCOL.md.
class PcConnection extends ChangeNotifier {
  PcConnection._(this.pc, this.transport) {
    transport.done.then((_) {
      connected = false;
      _flushTimer?.cancel();
      if (!_disposed) notifyListeners();
    });
    _flushTimer = Timer.periodic(Duration(milliseconds: transport is BleTransport ? 30 : 15), (_) => _flush());
    if (transport is BleTransport) {
      _pongSub = transport.messages.where((m) => m['t'] == 'pong').listen((_) => _lastPong = DateTime.now());
      _heartbeat = Timer.periodic(const Duration(seconds: 4), (_) {
        if (!connected) return;
        if (DateTime.now().difference(_lastPong) > const Duration(seconds: 14)) {
          debugPrint('Bluetooth: no answer from the PC for 14 s; closing the link');
          transport.close();
          return;
        }
        transport.send({'t': 'ping'});
      });
    }
  }

  // Bluetooth heartbeat (Wi-Fi has the WebSocket's own pings).
  Timer? _heartbeat;
  StreamSubscription? _pongSub;
  DateTime _lastPong = DateTime.now();

  /// For tests: a connection that is already past `welcome`.
  @visibleForTesting
  PcConnection.forTest(this.pc, this.transport, {Map<String, dynamic> welcome = const {}}) {
    transport.done.then((_) {
      connected = false;
      if (!_disposed) notifyListeners();
    });
    _applyWelcome(welcome);
  }

  final PcEntry pc;
  final Transport transport;
  bool connected = true;
  bool screenAllowed = false;
  List<MonitorInfo> monitors = [];

  /// The monitor last shown in a screen view (-1 = the main one), so going full screen (a new view) keeps it.
  int shownMonitor = -1;
  Map<String, dynamic>? _challenge;
  Timer? _flushTimer;

  /// Bluetooth: screen view works, but small and at a few frames per second.
  bool slowLink = false;

  /// This phone's address as the PC sees it (Bluetooth address or IP).
  String seenAs = '';

  /// Ticks each time keyboard focus on the PC lands in a text field (search box, form, Notepad...).
  final textFieldFocused = ValueNotifier<int>(0);
  bool inTextField = false;

  /// Title of an administrator window (e.g. Task Manager) that's in front on the PC. Windows ignores
  /// input from PC Remote while it's there, unless PC Remote runs as administrator too.
  String? blockedBy;

  /// Why the PC disconnected this phone (another phone took over, or this phone reconnected elsewhere).
  String? kickedReason;

  // ---- fingerprint unlock
  /// The PC is at the lock screen (`locked` broadcasts).
  bool locked = false;

  /// While locked: the PC lets this phone's touchpad/keyboard drive the lock screen (type the PIN).
  bool lockInput = false;

  /// The PC understands number-pad key names (PC Remote 1.0.9+); older PCs get the Numbers tab as text.
  bool numpadKeys = false;

  /// The PC opens Windows Settings pages on request (PC Remote 1.0.10+).
  bool settingsPages = false;

  /// The PC takes files and links from this phone (PC Remote 1.2.12+).
  bool canSendFiles = false, canSendText = false;

  /// Num Lock on the PC (reported by PC Remote 1.0.10+; null = unknown).
  bool? numLock;
  StreamSubscription? _locksSub;

  /// Opens a Windows Settings page on the PC: 'network', 'bluetooth', 'display' or 'sound'.
  void openSettings(String page) => transport.send({'t': 'settings', 'page': page});

  /// What the PC says about fingerprint unlock for this phone.
  UnlockStatus unlockStatus = UnlockStatus.unsupported;
  StreamSubscription? _lockSub, _unlockStatusSub;

  // ---- extra screen ("use this phone as another monitor")
  bool extraAllowed = false;
  ExtraState extraState = ExtraState.off;
  String? extraMessage;
  int extraWidth = 0, extraHeight = 0;

  /// PCs the user turned Extra screen on for during this app run. If the connection drops and comes back,
  /// it is switched on again automatically (the PC keeps the screen for 30 s, so windows stay put).
  static final Set<String> _extraWanted = {};
  StreamSubscription? _xsSub, _focusSub, _blockedSub, _kickSub;

  double _mx = 0, _my = 0, _sx = 0, _sy = 0;

  // ------------------------------------------------------------ connect

  /// Opens a link (Wi-Fi first unless [bluetooth]) and runs the hello/challenge step.
  /// [offer]: the PC's answer to an internet knock (see [RemoteLink]): its addresses are tried all at once,
  /// together with hole punching; whichever works first is used.
  static Future<PcConnection> open(PcEntry pc, {bool bluetooth = false, RemoteOffer? offer}) async {
    Transport t;
    if (offer != null) {
      t = await _raceInternet(offer);
    } else if (bluetooth || !pc.hasWifi) {
      // From a Bluetooth QR code we only know the PC's id: find the nearby PC Remote device that has it.
      if (pc.bleId == null && !pc.id.startsWith('ble:') && !pc.id.startsWith('ip:')) {
        pc.bleId = await BleTransport.findPc(pc.id);
      }
      if (pc.bleId == null) {
        throw const SocketException("Couldn't find this PC over Bluetooth. Keep the phone close and check Bluetooth is on in PC Remote.");
      }
      try {
        t = await BleTransport.connect(pc.bleId!);
      } catch (_) {
        // The saved Bluetooth id may be stale (e.g. PC's adapter changed); look it up again once.
        if (pc.id.startsWith('ble:')) rethrow;
        pc.bleId = await BleTransport.findPc(pc.id);
        if (pc.bleId == null) rethrow;
        t = await BleTransport.connect(pc.bleId!);
      }
    } else {
      t = await WsTransport.connect(pc.hosts, pc.port);
    }
    // Remember the address that worked, also one the PC sent through the meeting point (its current address
    // on this network, when the saved ones were old).
    if (t is WsTransport && !t.internet) pc.rememberHost(t.host);

    final c = PcConnection._(pc, t);
    try {
      // Protocol v2: an ephemeral key per connection; the PC signs its half with its identity key.
      final eph = EphemeralKey.generate();
      final phoneEpkB64 = base64.encode(eph.publicRaw);
      final reply = c._next({'challenge', 'denied'});
      await t.send({'t': 'hi', 'v': 2, 'epk': phoneEpkB64});
      final ch = await reply;
      if (ch['t'] == 'denied') throw PcBusy(ch['reason'] as String? ?? 'The PC refused the connection.');
      if (ch['epk'] is! String || ch['idk'] is! String || ch['hsig'] is! String) throw PcNeedsUpdate();
      final idk = base64.decode(ch['idk'] as String);
      if (!verifyHandshake(idk, 'pcremote-hs|$phoneEpkB64|${ch['epk']}', base64.decode(ch['hsig'] as String))) {
        throw PcIdentityChanged(pc.fingerprint ?? '', '');
      }
      final fp = identityFingerprint(idk);
      c._challenge = ch;

      // A Bluetooth scan result only learns the PC's real id now; pick up anything we saved for it.
      final realId = ch['id'] as String? ?? pc.id;
      final saved = Store.instance.savedPcs.where((e) => e.id == realId).firstOrNull;
      if (saved != null && saved != pc) {
        pc.token ??= saved.token;
        pc.passwordKey ??= saved.passwordKey;
        for (final h in saved.hosts) {
          if (!pc.hosts.contains(h)) pc.hosts.add(h);
        }
        pc.bleId ??= saved.bleId;
      }
      // Pinning: the QR code's fp=, or what we saw the first time we connected.
      final expected = pc.fingerprint ?? saved?.fingerprint;
      if (expected != null && expected != fp) throw PcIdentityChanged(expected, fp);
      pc.fingerprint = fp;

      final pcEpk = base64.decode(ch['epk'] as String);
      final (up, down) = SecureChannel.deriveKeys(eph.agree(pcEpk), eph.publicRaw, pcEpk);
      t.secure = SecureChannel.phone(up, down); // everything from here on (auth included) is encrypted

      pc.id = realId;
      pc.name = ch['name'] as String? ?? pc.name;
      pc.hasPassword = ch['pw'] == true;
      return c;
    } catch (_) {
      await t.close();
      rethrow;
    }
  }

  static Future<Transport> _raceInternet(RemoteOffer offer) {
    final done = Completer<Transport>();
    var left = 0;
    Object? lastError;
    void lose(Object e) {
      lastError = e;
      if (--left == 0 && !done.isCompleted) done.completeError(lastError ?? const SocketException('No way through to the PC'));
    }

    if (offer.ws.isNotEmpty) {
      left++;
      WsTransport.connectUrls(offer.ws).then((t) => done.isCompleted ? t.close() : done.complete(t), onError: lose);
    }
    final port = offer.port;
    if (port != null && offer.udp.isNotEmpty) {
      left++;
      UdpLink.punchThrough(port, offer.udp, offer.connId, offer.punchTag).then((link) {
        if (link == null) {
          port.close();
          return lose(const SocketException("Couldn't punch through to the PC (both routers are strict)"));
        }
        done.isCompleted ? link.dispose() : done.complete(UdpTransport(link));
      }, onError: lose);
    } else {
      port?.close();
    }
    if (left == 0) return Future.error(const SocketException('The PC sent no address to connect to'));
    return done.future;
  }

  /// Authenticates. Throws [PasswordRequired] when the user must type the PC's password.
  /// [onAsking]: the PC is asking its user whether this phone may connect (it isn't ★ trusted there).
  Future<void> login({String? password, void Function()? onAsking}) async {
    final ch = _challenge!;
    final nonce = ch['nonce'] as String;
    final msg = <String, dynamic>{
      't': 'auth',
      'dev': await _deviceName(),
      'pid': Store.instance.phoneId,
      'recv': ['files'], // this phone can receive files from the PC
      // This phone's id changed once (it's stable now): the PC moves its settings from the old one.
      if (Store.instance.previousPhoneId != null) 'prevPid': Store.instance.previousPhoneId,
      if (transport is BleTransport) 'mtu': (transport as BleTransport).mtu,
      // Proof of the internet link key; the PC requires it for connections from outside its network.
      if (pc.remoteKey != null) 'rk': RemoteLink(pc.remoteKey!).proof(nonce),
    };
    String? newKey;

    if (ch['pw'] == true) {
      if (password != null) {
        newKey = sha256.convert(utf8.encode('${pc.id}:$password')).toString();
        msg['mac'] = _mac(newKey, nonce);
      } else {
        if (pc.token != null) msg['tk'] = pc.token;
        if (pc.passwordKey != null) msg['mac'] = _mac(pc.passwordKey!, nonce);
        if (!msg.containsKey('tk') && !msg.containsKey('mac')) throw PasswordRequired();
      }
    }

    final reply = _authReply(onAsking);
    await transport.send(msg);
    final r = await reply;

    if (r['t'] == 'denied') {
      // Too many phones already connected (and none idle): not a password problem.
      if (r['code'] == 'busy') throw PcBusy(r['reason'] as String? ?? 'This PC is busy with another phone.');
      if (r['code'] == 'remote') throw RemoteRefused(r['reason'] as String? ?? 'The PC refused the internet connection.');
      if (password != null) throw PasswordRequired(wrong: true);
      // Saved token/key is stale (PC restarted or password changed).
      pc.token = null;
      pc.passwordKey = null;
      throw PasswordRequired();
    }

    if (newKey != null) pc.passwordKey = newKey;
    // Both ends must support it (an old Bluetooth layout cached on the phone has no picture channel).
    screenAllowed = r['screen'] == true && transport.supportsScreen;
    extraAllowed = r['extra'] == true && transport.supportsScreen;
    slowLink = r['slow'] == true;
    seenAs = r['you'] as String? ?? '';
    _setMonitors(r['monitors']);
    _applyWelcome(r);
    _xsSub = transport.messages.where((m) => m['t'] == 'xs').listen(_onExtraMessage);
    _kickSub = transport.messages.where((m) => m['t'] == 'kicked').listen((m) {
      kickedReason = m['reason'] as String?;
      _notify();
    });
    _blockedSub = transport.messages.where((m) => m['t'] == 'blocked').listen((m) {
      blockedBy = m['app'] as String?;
      _notify();
    });
    _focusSub = transport.messages.where((m) => m['t'] == 'focus').listen((m) {
      inTextField = m['text'] == true;
      if (inTextField) textFieldFocused.value++; // a new value even when moving between two text fields
    });
    // Another phone that asked to watch this one (Watch a phone) isn't a PC to keep in the list.
    if (!pc.isPeerPhone) await Store.instance.savePc(pc);
  }

  void _applyWelcome(Map<String, dynamic> r) {
    if (r['ver'] is String && !pc.isPeerPhone) Store.instance.setPcVersion(pc.id, r['ver'] as String); // PC 1.7.13+
    unlockStatus = UnlockStatus.parse(r['unlock']);
    locked = r['locked'] == true;
    lockInput = r['lockInput'] == true;
    numpadKeys = (r['keys'] as List?)?.contains('numpad') ?? false;
    settingsPages = (r['keys'] as List?)?.contains('settings') ?? false;
    canSendFiles = (r['keys'] as List?)?.contains('files') ?? false;
    canSendText = (r['keys'] as List?)?.contains('text') ?? false;
    if (r['numLock'] is bool) numLock = r['numLock'] as bool;
    _takeLinkKey(r['rk']);
    // The PC gives its link key once this phone is trusted / My phone (or access from anywhere is turned on).
    _rkSub ??= transport.messages.where((m) => m['t'] == 'rk').listen((m) => _takeLinkKey(m['rk']));
    _locksSub ??= transport.messages.where((m) => m['t'] == 'locks').listen((m) {
      if (m['num'] is bool) numLock = m['num'] as bool;
      _notify();
    });
    _lockSub = transport.messages.where((m) => m['t'] == 'locked').listen((m) {
      locked = m['on'] == true;
      lockInput = locked && m['lockInput'] == true;
      _notify();
    });
    // The PC tells us when the user approves (or removes) this phone while we're connected.
    _unlockStatusSub = transport.messages.where((m) => m['t'] == 'unlock_status').listen((m) {
      unlockStatus = UnlockStatus.parse(m['unlock']);
      _notify();
    });
  }

  StreamSubscription? _rkSub;

  /// The PC's internet link key (My phone / trusted): with it this phone finds "Send to my phone" messages and
  /// invites from this PC, and can reach it from other networks.
  void _takeLinkKey(Object? rk) {
    if (rk is! String || rk.isEmpty || rk == pc.remoteKey) return;
    pc.remoteKey = rk;
    Store.instance.savePc(pc);
  }

  void setUnlockStatus(UnlockStatus s) {
    if (s == unlockStatus) return;
    unlockStatus = s;
    _notify();
  }

  /// Sends [msg] and waits for the first reply whose `t` is in [replyTypes].
  Future<Map<String, dynamic>> request(Map<String, dynamic> msg, Set<String> replyTypes,
      {Duration timeout = const Duration(seconds: 10)}) async {
    final reply = _next(replyTypes, timeout: timeout);
    await transport.send(msg);
    return reply;
  }

  void _setMonitors(Object? list) {
    if (list is! List) return;
    monitors = list
        .map((m) => MonitorInfo(m['i'] as int, m['w'] as int, m['h'] as int, m['primary'] == true,
            device: m['dev'] as String? ?? '', isPhone: m['phone'] == true))
        .toList();
  }

  // ------------------------------------------------------- extra screen

  /// Call once the UI knows the phone's screen size (physical pixels, current orientation).
  void resumeExtraIfWanted(int width, int height) {
    if (_extraWanted.contains(pc.id) && extraState == ExtraState.off) setExtra(true, width, height);
  }

  void setExtra(bool on, int width, int height) {
    if (on) {
      _extraWanted.add(pc.id);
      extraState = ExtraState.starting;
      extraMessage = null;
      transport.send({'t': 'xs', 'on': true, 'w': width, 'h': height});
    } else {
      _extraWanted.remove(pc.id);
      extraState = ExtraState.off;
      extraMessage = null;
      transport.send({'t': 'xs', 'on': false});
    }
    _notify();
  }

  /// The phone was rotated while the extra screen is on: reshape it (the PC keeps its windows).
  void refitExtra(int width, int height) {
    if (extraState != ExtraState.on) return;
    transport.send({'t': 'xs', 'on': true, 'w': width, 'h': height});
  }

  void _onExtraMessage(Map<String, dynamic> m) {
    if (m['state'] == 'approve') {
      extraState = ExtraState.approve;
      extraMessage = m['message'] as String?;
    } else if (m['on'] == true) {
      extraState = ExtraState.on;
      extraWidth = (m['w'] as num?)?.toInt() ?? 0;
      extraHeight = (m['h'] as num?)?.toInt() ?? 0;
      extraMessage = null;
    } else {
      final error = m['error'] as String?;
      extraState = error != null ? ExtraState.error : ExtraState.off;
      extraMessage = error;
      if (error != null) _extraWanted.remove(pc.id);
    }
    _setMonitors(m['monitors']);
    _notify();
  }

  /// The PC's open windows, for "Move windows".
  Future<List<PcWindow>> listWindows() async {
    final reply = _next({'wins'});
    await transport.send({'t': 'wins'});
    final r = await reply;
    return ((r['list'] as List?) ?? [])
        .map((w) => PcWindow(w['h'] as String, w['title'] as String? ?? '', w['app'] as String? ?? '', w['here'] == true))
        .toList();
  }

  /// Moves a PC window: to this phone's extra screen (default), back where it came from ([back]),
  /// or to a specific PC screen ([toDevice], a monitor's device name).
  Future<bool> moveWindow(String handle, {bool back = false, String? toDevice}) async {
    final reply = _next({'moved'});
    await transport.send({
      't': 'movewin',
      'h': handle,
      if (back) 'to': 'back',
      if (toDevice != null) ...{'to': 'dev', 'dev': toDevice},
    });
    final r = await reply;
    _setMonitors(r['monitors']);
    return r['ok'] == true;
  }

  void _notify() {
    if (!_disposed) notifyListeners();
  }

  static String _mac(String keyHex, String nonce) {
    final key = List<int>.generate(keyHex.length ~/ 2, (i) => int.parse(keyHex.substring(i * 2, i * 2 + 2), radix: 16));
    return Hmac(sha256, key).convert(utf8.encode(nonce)).toString();
  }

  /// This phone's name as PCs show it ("Samsung SM-S921B").
  static Future<String> deviceName() => _deviceName();

  static String? _cachedName;
  static Future<String> _deviceName() async {
    if (_cachedName != null) return _cachedName!;
    try {
      final info = DeviceInfoPlugin();
      if (Platform.isAndroid) {
        final a = await info.androidInfo;
        _cachedName = '${a.manufacturer[0].toUpperCase()}${a.manufacturer.substring(1)} ${a.model}';
      } else if (Platform.isIOS) {
        _cachedName = (await info.iosInfo).name;
      }
    } catch (_) {}
    return _cachedName ??= 'Phone';
  }

  /// The PC's answer to `auth`. If it says `asking` (someone at the PC has to allow this phone), waits up to
  /// 100 s more instead of 10.
  Future<Map<String, dynamic>> _authReply(void Function()? onAsking) {
    final done = Completer<Map<String, dynamic>>();
    Timer? timer;
    void arm(Duration d) {
      timer?.cancel();
      timer = Timer(d, () {
        if (!done.isCompleted) done.completeError(TimeoutException('The PC did not answer'));
      });
    }

    final sub = transport.messages.listen((m) {
      if (m['t'] == 'asking') {
        onAsking?.call();
        arm(const Duration(seconds: 100));
      } else if ((m['t'] == 'welcome' || m['t'] == 'denied') && !done.isCompleted) {
        done.complete(m);
      }
    }, onError: (Object e) {
      if (!done.isCompleted) done.completeError(e);
    }, onDone: () {
      if (!done.isCompleted) done.completeError(TimeoutException('The PC closed the connection'));
    });
    arm(const Duration(seconds: 10));
    return done.future.whenComplete(() {
      timer?.cancel();
      sub.cancel();
    });
  }

  Future<Map<String, dynamic>> _next(Set<String> types, {Duration timeout = const Duration(seconds: 10)}) => transport.messages
      .firstWhere((m) => types.contains(m['t']))
      .timeout(timeout, onTimeout: () => throw TimeoutException('The PC did not answer'));

  // -------------------------------------------------------------- input

  /// Relative mouse movement in PC pixels. Batched and sent every frame.
  void move(double dx, double dy) {
    _mx += dx;
    _my += dy;
  }

  /// Scroll in wheel units (120 = one notch). Positive y scrolls up, positive x scrolls right.
  void scroll(double dx, double dy) {
    _sx += dx;
    _sy += dy;
  }

  /// For tests: what the 15/30 ms timer does.
  @visibleForTesting
  void flushNow() => _flush();

  /// Sends the moves, scrolls and pointer position gathered since the last time. On a link that's behind
  /// (Bluetooth with a full send buffer) they keep adding up and go as one message once it catches up, instead of
  /// queueing every small step ([force]: a click is coming, the pointer must be in place first).
  void _flush({bool force = false}) {
    if (!connected) return;
    final t = transport;
    if (!force && t is BusyTransport && (t as BusyTransport).busy) return;
    final p = _pendingPoint;
    if (p != null) {
      _pendingPoint = null;
      transport.send({'t': 'a', 'x': p.$1, 'y': p.$2});
    }
    if (_mx.abs() >= 0.5 || _my.abs() >= 0.5) {
      transport.send({'t': 'm', 'dx': _round(_mx), 'dy': _round(_my)});
      _mx = _my = 0;
    }
    final sx = _sx.truncate(), sy = _sy.truncate();
    if (sx != 0 || sy != 0) {
      transport.send({'t': 'w', 'dx': sx, 'dy': sy});
      _sx -= sx;
      _sy -= sy;
    }
  }

  static double _round(double v) => (v * 100).roundToDouble() / 100;

  /// [button] is 'l', 'r' or 'm'; [action] is 'click', 'dbl', 'down' or 'up'.
  void mouseButton(String button, [String action = 'click']) {
    _flush(force: true); // make sure the pointer is where the user thinks it is
    // "Primary mouse button: right" (left-handed): swap the two everywhere.
    if (Store.instance.primaryRight) button = button == 'l' ? 'r' : button == 'r' ? 'l' : button;
    transport.send({'t': 'b', 'b': button, 'a': action});
  }

  void typeText(String text) {
    if (text.isEmpty) return;
    // Keep Bluetooth messages small.
    const max = 120;
    for (var i = 0; i < text.length; i += max) {
      transport.send({'t': 'txt', 'v': text.substring(i, (i + max).clamp(0, text.length))});
    }
  }

  void key(String name, [List<String> mods = const []]) =>
      transport.send({'t': 'k', 'k': name, if (mods.isNotEmpty) 'mods': mods});

  /// Things the Ctrl+Alt+Del screen offers: 'lock', 'taskmgr' or 'signout'.
  void power(String action) => transport.send({'t': 'power', 'do': action});

  void keyDown(String name) => transport.send({'t': 'kd', 'k': name});
  void keyUp(String name) => transport.send({'t': 'ku', 'k': name});

  /// Absolute pointer position on the streamed monitor, 0..1.
  /// Only the newest position is sent on each flush tick (every 15 ms on Wi-Fi, 30 ms on Bluetooth), so
  /// dragging on the screen picture can't build up a queue on a slow link. Clicks flush it first.
  void pointAt(double x, double y) => _pendingPoint = (_round4(x), _round4(y));
  (double, double)? _pendingPoint;
  static double _round4(double v) => (v * 10000).roundToDouble() / 10000;

  // -------------------------------------------------------- screen view

  Stream<Uint8List> get frames => transport.frames;

  /// Streams a PC monitor ([device] name preferred, else [monitor] index), or this phone's extra screen.
  /// Which screen view currently owns the picture stream. When a view is swapped (e.g. entering full
  /// screen), the new one starts before the old one is disposed; only the current owner may stop it.
  int _screenOwner = 0;

  /// Returns this view's owner number; pass it to [stopScreen].
  ///
  /// [video]: ask for H.264 video (the PC answers with "codec"; Bluetooth and older PCs keep JPEG pictures).
  int startScreen({int monitor = -1, String? device, bool extra = false, int maxWidth = 1280, int quality = 60, int fps = 15, bool video = false, int videoFps = 30}) =>
      _sendScreenStart({
        't': 'scr',
        'on': true,
        'mon': monitor,
        if (device != null) 'dev': device,
        if (extra) 'xs': true,
        'w': maxWidth,
        'q': quality,
        'fps': fps,
        if (video) 'vc': ['h264'],
        if (video) 'vfps': videoFps,
      });

  void stopScreen(int owner) {
    if (owner == _screenOwner) transport.send({'t': 'scr', 'on': false});
  }

  int _sendScreenStart(Map<String, dynamic> msg) {
    transport.send(msg);
    return ++_screenOwner;
  }

  void ackFrame() => transport.send({'t': 'ack'});

  /// The video decoder lost track: the PC sends a full picture next.
  void requestKeyframe() => transport.send({'t': 'kf'});

  Stream<Map<String, dynamic>> get messages => transport.messages;

  Future<void> disconnect() async {
    _flushTimer?.cancel();
    _heartbeat?.cancel();
    connected = false;
    try {
      await transport.send({'t': 'bye'});
    } catch (_) {}
    await transport.close();
  }

  bool _disposed = false;

  @override
  void dispose() {
    _disposed = true;
    _flushTimer?.cancel();
    _heartbeat?.cancel();
    _pongSub?.cancel();
    _xsSub?.cancel();
    _focusSub?.cancel();
    _blockedSub?.cancel();
    _kickSub?.cancel();
    _lockSub?.cancel();
    _locksSub?.cancel();
    _rkSub?.cancel();
    _unlockStatusSub?.cancel();
    textFieldFocused.dispose();
    super.dispose();
  }
}
