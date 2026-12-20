import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import '../connection.dart';
import '../transport.dart';

/// Sharing this phone's screen with a PC: the PC asked for it (View phone on a trusted phone, then this phone
/// typed its code). Android asks first ("Start recording or casting?", where the entire screen or one app can be
/// picked); while sharing, a notification with Stop shows.
///
/// Control (step 2): with PC Remote's accessibility service on (Settings › Accessibility, once), the PC's
/// {t: "pvin", g: [x, y, …], ms} (a finger through points 0..1 across the screen; one point = tap or press) and
/// {t: "pvin", a: back|home|recents|notifications} are done here, only while sharing (not paused). The PC is told
/// whether control is on with {t: "pvctl", on}.
///
/// Here: Pause / Resume, Change what's shared (pick another app or the entire screen again), Stop. When Android
/// ends the capture by itself (for example the one app being shared was closed), the connection stays and this
/// offers to pick again. Leaving this page (Back) stops sharing and disconnects.
///
/// Packets on the frame stream, the same as the PC's own video: 'V' ‖ flags (bit 0 = keyframe) ‖ width u16 BE ‖
/// height u16 BE ‖ Annex-B access unit. The PC confirms each with {t: "pvack"}; at most [maxInFlight] wait, so a slow
/// link skips pictures instead of falling behind (and then waits for the next full picture). {t: "pvstate",
/// paused, why} tells the PC when nothing is being shown for a while.
class ShareScreen extends StatefulWidget {
  const ShareScreen({super.key, required this.conn});
  final PcConnection conn;

  @override
  State<ShareScreen> createState() => _ShareScreenState();
}

enum _Share { asking, sharing, paused, lost, ended }

class _ShareScreenState extends State<ShareScreen> with WidgetsBindingObserver {
  static const _ch = MethodChannel('pcremote/share');
  static const _control = MethodChannel('pcremote/control');
  bool _canControl = false;
  static const _events = EventChannel('pcremote/share/frames');
  static const maxInFlight = 3;

  PcConnection get _c => widget.conn;
  StreamSubscription? _frameSub, _msgSub;
  _Share _state = _Share.asking;
  String _status = 'Waiting for your OK…';
  bool _announced = false; // the PC got {pv, on: true}
  bool _changing = false;
  int _inFlight = 0;
  bool _waitKey = true;

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
    _checkControl();
    // Android connects the accessibility service a moment after it's turned on (often after this page is back),
    // so keep looking while sharing; the PC hears only changes.
    _controlPoll = Timer.periodic(const Duration(seconds: 2), (_) {
      if (_state != _Share.ended) _checkControl();
    });
    _msgSub = _c.transport.messages.listen((m) {
      if (m['t'] == 'pvack') {
        if (_inFlight > 0) _inFlight--;
      } else if (m['t'] == 'pvin') {
        _onInput(m);
      } else if (m['t'] == 'pv' && m['on'] == false) {
        _end(m['reason'] as String? ?? '${_c.pc.name} stopped watching.', tellPc: false);
      }
    });
    _c.transport.done.then((_) => _end('The connection to ${_c.pc.name} ended.', tellPc: false));
    _frameSub = _events.receiveBroadcastStream().listen(_onEvent);
    WidgetsBinding.instance.addPostFrameCallback((_) => _pick());
  }

  // Back from Settings › Accessibility: is control on now?
  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    if (state == AppLifecycleState.resumed) _checkControl();
  }

  Future<void> _checkControl() async {
    bool on = false;
    try {
      on = await _control.invokeMethod<bool>('enabled') ?? false;
    } catch (_) {}
    if (!mounted) return;
    final changed = on != _canControl;
    if (changed) setState(() => _canControl = on);
    if ((changed || !_ctlSent) && _announced && _state != _Share.ended) {
      _ctlSent = true;
      _c.transport.send({'t': 'pvctl', 'on': on});
    }
  }

  bool _ctlSent = false;
  Timer? _controlPoll;

  /// What the PC asked for: only while sharing (not paused or picking) and with control on.
  void _onInput(Map<String, dynamic> m) {
    if (_state != _Share.sharing || !_canControl) return;
    final a = m['a'];
    if (a is String) {
      _control.invokeMethod('global', {'a': a});
      return;
    }
    final g = m['g'];
    if (g is List && g.length >= 2 && g.length <= 400) {
      final pts = [for (final v in g) (v is num ? v.toDouble() : 0.0).clamp(0.0, 1.0)];
      final ms = (m['ms'] is num ? (m['ms'] as num).toInt() : 60).clamp(1, 10000);
      _control.invokeMethod('gesture', {'pts': pts, 'ms': ms});
    }
  }

  /// Asks Android to capture (it offers the entire screen or one app), then starts or resumes showing on the PC.
  Future<void> _pick() async {
    final t = _c.transport;
    if (t is! FrameSender) {
      _end('Sharing the screen needs Wi-Fi or the internet; Bluetooth is too slow for it.');
      return;
    }
    final internet = t.label == 'Internet';
    setState(() {
      _state = _Share.asking;
      _status = 'Waiting for your OK…';
    });
    Map? size;
    try {
      _bitrate = _maxBitrate = internet ? 2500000 : (_c.pc.isPeerPhone ? 5000000 : 6000000);
      size = await _ch.invokeMapMethod('start', {
        'maxSide': internet ? 1600 : 1920,
        'bitrate': _bitrate,
        'fps': 30,
        // Another phone sees the entire screen (Change what's shared isn't offered there).
        'entire': _c.pc.isPeerPhone,
        // A sleeping screen shows the other phone nothing: keep it on while sharing (only then).
        'keepScreenOn': _c.pc.isPeerPhone,
      });
    } catch (e) {
      _lost("Couldn't start sharing: $e");
      return;
    }
    if (!mounted || _state == _Share.ended) {
      _ch.invokeMethod('stop');
      return;
    }
    if (size != null && size['error'] != null) {
      final why = "Sharing didn't start on this phone: ${size['error']}";
      _announced ? _lost(why) : _end(why);
      return;
    }
    if (size == null) {
      if (!_announced) {
        _end("You didn't allow sharing the screen, so ${_c.pc.name} can't see it.");
      } else {
        _lost('Nothing is shared now. Pick the entire screen or an app, or stop.');
      }
      return;
    }
    _inFlight = 0;
    _waitKey = true;
    if (!_announced) {
      _announced = true;
      await _c.transport.send({'t': 'pv', 'on': true, 'w': size['w'], 'h': size['h']});
      _ctlSent = true;
      await _c.transport.send({'t': 'pvctl', 'on': _canControl});
    } else {
      await _c.transport.send({'t': 'pvstate', 'paused': false});
    }
    if (!mounted || _state == _Share.ended) return;
    setState(() {
      _state = _Share.sharing;
      _status = '${_c.pc.name} can see your screen.';
    });
  }

  void _onEvent(dynamic e) {
    if (e is! Map || _state == _Share.ended) return;
    if (e['stopped'] == true) {
      if (e['by'] == 'user') {
        _end('Sharing stopped.');
      } else if (!_changing && _state != _Share.asking) {
        _lost('Android stopped sharing (for example, the app you shared was closed). Pick again to go on.');
      }
      return;
    }
    if (_state != _Share.sharing) return;
    final data = e['data'];
    if (data is! Uint8List) return;
    final key = e['key'] == true;
    if (_waitKey && !key) return; // after a skipped picture the next ones can't be decoded: wait for a full one
    if (_inFlight >= maxInFlight) {
      _waitKey = true;
      _slower();
      _ch.invokeMethod('key');
      return;
    }
    _maybeFaster();
    _waitKey = false;
    final w = e['w'] as int, h = e['h'] as int;
    final p = Uint8List(6 + data.length)
      ..[0] = 0x56 // 'V'
      ..[1] = key ? 1 : 0
      ..[2] = w >> 8
      ..[3] = w & 255
      ..[4] = h >> 8
      ..[5] = h & 255
      ..setRange(6, 6 + data.length, data);
    _inFlight++;
    (_c.transport as FrameSender).sendFrame(p);
  }

  // ---- bitrate: camera pictures (everything moves) are many times bigger than a settings page. When they pile up,
  // the next full picture is lighter; once it keeps up for a while, a bit more again.
  int _bitrate = 6000000, _maxBitrate = 6000000;
  DateTime _lastSlow = DateTime.now(), _lastChange = DateTime.now();

  void _slower() {
    final now = DateTime.now();
    _lastSlow = now;
    if (now.difference(_lastChange) < const Duration(milliseconds: 700)) return;
    _setBitrate((_bitrate * 0.6).round().clamp(600000, _maxBitrate));
  }

  void _maybeFaster() {
    final now = DateTime.now();
    if (_bitrate >= _maxBitrate || now.difference(_lastSlow) < const Duration(seconds: 4) ||
        now.difference(_lastChange) < const Duration(seconds: 2)) {
      return;
    }
    _setBitrate((_bitrate * 1.25).round().clamp(600000, _maxBitrate));
  }

  void _setBitrate(int b) {
    _lastChange = DateTime.now();
    if (b == _bitrate) return;
    _bitrate = b;
    _ch.invokeMethod('bitrate', {'bps': b});
  }

  Future<void> _pause(bool on) async {
    if (_state != (on ? _Share.sharing : _Share.paused)) return;
    await _ch.invokeMethod('pause', {'on': on});
    _waitKey = true;
    _inFlight = 0;
    await _c.transport.send({'t': 'pvstate', 'paused': on, if (on) 'why': 'Paused on the phone.'});
    if (!mounted) return;
    setState(() {
      _state = on ? _Share.paused : _Share.sharing;
      _status = on ? 'Paused: ${_c.pc.name} sees nothing until you resume.' : '${_c.pc.name} can see your screen.';
    });
  }

  /// Pick another app or the entire screen: the capture starts over, the connection stays.
  Future<void> _change() async {
    if (_state == _Share.ended || _state == _Share.asking) return;
    _changing = true;
    await _c.transport.send({'t': 'pvstate', 'paused': true, 'why': 'The phone is picking what to share…'});
    await _ch.invokeMethod('stop');
    await _pick();
    _changing = false;
  }

  /// The capture ended but the connection is still there: offer to pick again.
  void _lost(String why) {
    if (_state == _Share.ended) return;
    if (_announced) _c.transport.send({'t': 'pvstate', 'paused': true, 'why': 'Nothing is shared on the phone right now.'});
    if (mounted) {
      setState(() {
        _state = _Share.lost;
        _status = why;
      });
    }
  }

  void _end(String why, {bool tellPc = true}) {
    if (_state == _Share.ended) return;
    _state = _Share.ended;
    _ch.invokeMethod('stop');
    if (tellPc && _announced) _c.transport.send({'t': 'pv', 'on': false});
    if (mounted) setState(() => _status = why);
  }

  Future<void> _stopAndLeave() async {
    _end('Sharing stopped.');
    if (mounted) Navigator.of(context).pop();
  }

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    _controlPoll?.cancel();
    _end('Sharing stopped.');
    _frameSub?.cancel();
    _msgSub?.cancel();
    if (_c.connected) _c.disconnect();
    _c.dispose();
    super.dispose();
  }

  /// Control from the PC: on (it can tap, swipe, Back / Home / Recent apps) or how to turn it on.
  Widget _controlCard(ColorScheme scheme) {
    if (_canControl) {
      return ListTile(
        leading: Icon(Icons.touch_app, color: scheme.primary),
        title: Text('${_c.pc.name} can also tap and swipe'),
        subtitle: const Text('Turn it off in Settings › Accessibility › PC Remote.'),
      );
    }
    return Card(
      child: Padding(
        padding: const EdgeInsets.fromLTRB(16, 12, 16, 8),
        child: Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
          Text('Control from the PC is off', style: Theme.of(context).textTheme.titleSmall),
          const SizedBox(height: 6),
          Text('To let ${_c.pc.name} tap, swipe and use Back, Home and Recent apps, turn on '
              'PC Remote in Settings › Accessibility (once). It only works while you share your screen here.\n\n'
              "If the switch is greyed out: open App info, tap ⋮ (top right) › Allow restricted settings, then try again.",
              style: TextStyle(color: scheme.outline)),
          Wrap(spacing: 8, children: [
            TextButton(onPressed: () => _control.invokeMethod('openSettings'), child: const Text('Open Accessibility')),
            TextButton(onPressed: () => _control.invokeMethod('appInfo'), child: const Text('App info')),
          ]),
        ]),
      ),
    );
  }

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    final live = _state == _Share.sharing;
    final icon = switch (_state) {
      _Share.sharing => Icons.screen_share,
      _Share.paused => Icons.pause_circle_outline,
      _ => Icons.stop_screen_share_outlined,
    };
    return Scaffold(
      appBar: AppBar(title: Text('Sharing with ${_c.pc.name}')),
      body: Center(
        child: SingleChildScrollView(
          padding: const EdgeInsets.all(32),
          child: Column(mainAxisSize: MainAxisSize.min, children: [
            Icon(icon, size: 72, color: live ? scheme.primary : scheme.outline),
            const SizedBox(height: 20),
            Text(_status, textAlign: TextAlign.center, style: Theme.of(context).textTheme.titleMedium),
            const SizedBox(height: 12),
            if (live && _c.pc.isPeerPhone)
              Padding(
                padding: const EdgeInsets.only(bottom: 8),
                child: Text('The screen stays on while sharing.', textAlign: TextAlign.center, style: TextStyle(color: scheme.outline)),
              ),
            if (live)
              Text('What you picked is shown on the PC, including notifications if you shared the entire screen. '
                  'Pause, change or stop here, or stop in the notification.'
                  '${_c.pc.isPeerPhone ? ' (It goes to the other phone, not to a PC.)' : ''}',
                  textAlign: TextAlign.center, style: TextStyle(color: scheme.outline)),
            if (_state != _Share.ended && !_c.pc.isPeerPhone) ...[
              const SizedBox(height: 20),
              _controlCard(scheme),
            ],
            const SizedBox(height: 28),
            if (_state == _Share.sharing || _state == _Share.paused)
              Padding(
                padding: const EdgeInsets.only(bottom: 12),
                child: OutlinedButton.icon(
                  onPressed: () => _pause(_state == _Share.sharing),
                  icon: Icon(_state == _Share.sharing ? Icons.pause : Icons.play_arrow),
                  label: Text(_state == _Share.sharing ? 'Pause' : 'Resume'),
                ),
              ),
            // Another phone sees the entire screen: no changing it (picking again only after Android stopped it).
            if (_state == _Share.lost || (!_c.pc.isPeerPhone && (_state == _Share.sharing || _state == _Share.paused)))
              Padding(
                padding: const EdgeInsets.only(bottom: 12),
                child: OutlinedButton.icon(
                  onPressed: _state == _Share.lost ? _pick : _change,
                  icon: const Icon(Icons.swap_horiz),
                  label: Text(_state == _Share.lost ? 'Pick what to share' : "Change what's shared"),
                ),
              ),
            FilledButton.icon(
              onPressed: _stopAndLeave,
              icon: Icon(_state == _Share.ended ? Icons.arrow_back : Icons.stop),
              label: Text(_state == _Share.ended ? 'Back' : 'Stop sharing'),
            ),
          ]),
        ),
      ),
    );
  }
}
