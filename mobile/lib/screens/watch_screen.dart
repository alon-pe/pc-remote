import 'dart:async';
import 'dart:typed_data';

import 'package:flutter/material.dart';
import 'package:wakelock_plus/wakelock_plus.dart';

import '../connect_code.dart';
import '../connection.dart';
import '../peer_watch.dart';
import '../storage.dart';
import '../video.dart';

/// Watch a phone: shows a code; the other phone types it (PC Remote › Enter a code), picks the entire screen or
/// one app, and its screen shows here. On the same Wi-Fi or over the internet (Wi-Fi or mobile data). See [PeerHost].
class WatchScreen extends StatefulWidget {
  const WatchScreen({super.key});

  @override
  State<WatchScreen> createState() => _WatchScreenState();
}

enum _Watch { starting, waiting, joined, watching, paused, ended }

class _WatchScreenState extends State<WatchScreen> {
  PeerHost? _host;
  final _stopCode = Completer<void>();
  _Watch _state = _Watch.starting;
  String? _code, _message, _pausedWhy;
  String _peer = 'the other phone';
  VideoDecoder? _video;
  Size? _size;
  bool _busy = false; // a packet is in the decoder
  final _queue = <Uint8List>[];

  @override
  void initState() {
    super.initState();
    WakelockPlus.enable();
    _start();
  }

  Future<void> _start() async {
    if (!VideoDecoder.supported) {
      return _end("This phone can't show video (no H.264 decoder), so it can't watch another phone.");
    }
    final host = _host = PeerHost(myName: await PcConnection.deviceName(), myId: 'ph-${Store.instance.phoneId}');
    host.onJoined = (name) => _set(() {
          _peer = name;
          _state = _Watch.joined;
        });
    host.onStart = (w, h) => _set(() => _state = _Watch.watching);
    host.onState = (paused, why) => _set(() {
          _state = paused ? _Watch.paused : _Watch.watching;
          _pausedWhy = why;
        });
    host.onFrame = _onFrame;
    host.onEnd = _end;
    try {
      await host.start();
    } catch (e) {
      return _end("Couldn't start waiting for the other phone: $e");
    }
    final code = ConnectCode.newCode();
    _set(() {
      _code = code;
      _state = _Watch.waiting;
    });
    // From another network the sharing phone knocks on the meeting point (as it does for a PC): answer it.
    host.answerKnocks(stop: _stopCode.future);
    final who = await ConnectCode.hold(code, host.link, stop: _stopCode.future);
    if (!mounted || _state == _Watch.ended) return;
    if (who == null && _state == _Watch.waiting) {
      _end(_stopCode.isCompleted ? 'Stopped.' : 'The code ran out (10 minutes). Make a new one to try again.');
    } else if (who != null && _state == _Watch.waiting) {
      _set(() => _peer = who.isEmpty ? _peer : who);
    }
  }

  void _set(VoidCallback f) {
    if (mounted && _state != _Watch.ended) setState(f);
  }

  /// Decodes in order, one at a time; confirms each so the sharing phone sends the next.
  void _onFrame(Uint8List p) {
    // At most a few wait here: the sharing phone sends the next only once one is confirmed.
    _queue.add(p);
    if (!_busy) _drain();
  }

  Future<void> _drain() async {
    _busy = true;
    while (_queue.isNotEmpty && _state != _Watch.ended) {
      final p = _queue.removeAt(0);
      final bd = ByteData.sublistView(p);
      final w = bd.getUint16(2), h = bd.getUint16(4);
      final v = _video ??= VideoDecoder();
      final ok = await v.feed(Uint8List.sublistView(p, 6), w, h, (p[1] & 1) == 1);
      _host?.ack();
      if (ok && (_size?.width != w || _size?.height != h || v.textureId == null)) {
        _set(() => _size = Size(w.toDouble(), h.toDouble()));
      }
    }
    _busy = false;
  }

  void _end(String why) {
    if (!mounted || _state == _Watch.ended) return;
    if (!_stopCode.isCompleted) _stopCode.complete();
    setState(() {
      _state = _Watch.ended;
      _message = why;
    });
    _host?.close();
    _video?.release();
    _video = null;
  }

  @override
  void dispose() {
    if (!_stopCode.isCompleted) _stopCode.complete();
    _host?.close();
    _video?.release();
    WakelockPlus.disable();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final showing = (_state == _Watch.watching || _state == _Watch.paused) && _size != null && _video?.textureId != null;
    if (showing) return _picture(context);
    final scheme = Theme.of(context).colorScheme;
    return Scaffold(
      appBar: AppBar(title: const Text('Watch a phone')),
      body: Center(
        child: SingleChildScrollView(
          padding: const EdgeInsets.all(32),
          child: Column(mainAxisSize: MainAxisSize.min, children: switch (_state) {
            _Watch.starting => [const CircularProgressIndicator()],
            _Watch.waiting => [
                Text('On the other phone: PC Remote › Enter a code, and type', textAlign: TextAlign.center,
                    style: Theme.of(context).textTheme.titleMedium),
                const SizedBox(height: 20),
                SelectableText('${_code!.substring(0, 3)} ${_code!.substring(3)}',
                    style: const TextStyle(fontSize: 48, fontWeight: FontWeight.w700, letterSpacing: 4,
                        fontFeatures: [FontFeature.tabularFigures()])),
                const SizedBox(height: 20),
                Text('Its screen shows here. Works on the same Wi-Fi or over the internet (Wi-Fi or mobile data). '
                    'The code works once, for 10 minutes.',
                    textAlign: TextAlign.center, style: TextStyle(color: scheme.outline)),
                const SizedBox(height: 28),
                OutlinedButton(onPressed: () => Navigator.pop(context), child: const Text('Cancel')),
              ],
            _Watch.joined || _Watch.watching || _Watch.paused => [
                const CircularProgressIndicator(),
                const SizedBox(height: 20),
                Text(_state == _Watch.paused ? (_pausedWhy ?? '$_peer paused.') : 'Waiting for $_peer to allow sharing its screen…',
                    textAlign: TextAlign.center, style: Theme.of(context).textTheme.titleMedium),
                const SizedBox(height: 28),
                OutlinedButton(onPressed: () => Navigator.pop(context), child: const Text('Stop')),
              ],
            _Watch.ended => [
                Icon(Icons.stop_screen_share_outlined, size: 64, color: scheme.outline),
                const SizedBox(height: 20),
                Text(_message ?? 'Stopped.', textAlign: TextAlign.center, style: Theme.of(context).textTheme.titleMedium),
                const SizedBox(height: 28),
                FilledButton(onPressed: () => Navigator.pop(context), child: const Text('Back')),
              ],
          }),
        ),
      ),
    );
  }

  /// The other phone's screen, as large as fits; pinch to zoom.
  Widget _picture(BuildContext context) {
    final size = _size!;
    return Scaffold(
      backgroundColor: Colors.black,
      body: SafeArea(
        child: Stack(children: [
          Positioned.fill(
            child: InteractiveViewer(
              maxScale: 5,
              child: Center(
                child: AspectRatio(
                  aspectRatio: size.width / size.height,
                  child: Texture(textureId: _video!.textureId!, filterQuality: FilterQuality.medium),
                ),
              ),
            ),
          ),
          if (_state == _Watch.paused)
            Positioned.fill(
              child: Container(
                color: Colors.black87,
                alignment: Alignment.center,
                padding: const EdgeInsets.all(32),
                child: Text(_pausedWhy ?? '$_peer paused.',
                    textAlign: TextAlign.center, style: const TextStyle(color: Colors.white, fontSize: 18)),
              ),
            ),
          Positioned(
            top: 8,
            left: 8,
            child: Material(
              color: Colors.black54,
              shape: const StadiumBorder(),
              child: Padding(
                padding: const EdgeInsets.fromLTRB(4, 0, 14, 0),
                child: Row(mainAxisSize: MainAxisSize.min, children: [
                  IconButton(
                    tooltip: 'Stop watching',
                    icon: const Icon(Icons.close, color: Colors.white),
                    onPressed: () => Navigator.pop(context),
                  ),
                  Text(_host?.viaInternet == true ? '$_peer · internet' : _peer, style: const TextStyle(color: Colors.white)),
                ]),
              ),
            ),
          ),
        ]),
      ),
    );
  }
}
