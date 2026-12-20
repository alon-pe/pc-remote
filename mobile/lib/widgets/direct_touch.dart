import 'dart:async';
import 'dart:math' as math;

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import '../connection.dart';
import '../storage.dart';

/// Turns touches on a picture of a PC screen into mouse input at that spot:
///   tap = click · long-press = right-click · drag = drag (left button held) · two fingers = scroll.
/// Feed it raw pointer events from a Listener whose child is exactly the picture ([size]).
class DirectTouch {
  DirectTouch(this.conn);
  final PcConnection conn;

  /// Size of the picture on the phone, in logical pixels.
  Size size = Size.zero;

  /// Where the PC pointer is going, shown on the phone right away (the picture lags on Bluetooth).
  final marker = ValueNotifier<Offset?>(null);
  Timer? _markerTimer;

  final Map<int, Offset> _pointers = {};
  Offset _downPos = Offset.zero;
  DateTime _downAt = DateTime.now();
  double _travel = 0;
  int _maxPointers = 0;
  bool _dragging = false, _longPressed = false;
  Timer? _longPressTimer;
  DateTime _lastPoint = DateTime.fromMillisecondsSinceEpoch(0);

  // Double-tap help: Windows only counts a double-click when both clicks land within a few pixels.
  Offset? _lastTapPos;
  DateTime _lastTapAt = DateTime.fromMillisecondsSinceEpoch(0);

  void _point(Offset p, {bool force = false}) {
    _markerTimer?.cancel();
    marker.value = p;
    final now = DateTime.now();
    if (!force && now.difference(_lastPoint).inMilliseconds < 16) return; // ~60 updates/s is plenty
    _lastPoint = now;
    if (size.isEmpty) return;
    conn.pointAt((p.dx / size.width).clamp(0.0, 1.0), (p.dy / size.height).clamp(0.0, 1.0));
  }

  void _haptic() {
    if (Store.instance.haptics) HapticFeedback.selectionClick();
  }

  void down(PointerDownEvent e) {
    if (_pointers.isEmpty) {
      _downPos = e.localPosition;
      _downAt = DateTime.now();
      _travel = 0;
      _maxPointers = 0;
      _longPressed = false;
      _longPressTimer = Timer(const Duration(milliseconds: 550), () {
        if (_pointers.length == 1 && !_dragging && _travel < 10) {
          _longPressed = true;
          _point(_downPos, force: true);
          conn.mouseButton('r');
          HapticFeedback.mediumImpact();
        }
      });
    }
    _pointers[e.pointer] = e.localPosition;
    _maxPointers = math.max(_maxPointers, _pointers.length);
    if (_pointers.length > 1) _longPressTimer?.cancel();
  }

  void move(PointerMoveEvent e) {
    final prev = _pointers[e.pointer];
    if (prev == null) return;
    final d = e.localPosition - prev;
    _pointers[e.pointer] = e.localPosition;
    _travel += d.distance;

    if (_pointers.length == 1 && _maxPointers == 1 && !_longPressed) {
      if (!_dragging && _travel > 10) {
        _longPressTimer?.cancel();
        _dragging = true;
        _point(_downPos, force: true);
        conn.mouseButton('l', 'down');
        _haptic();
      }
      if (_dragging) _point(e.localPosition);
    } else if (_pointers.length == 2) {
      final mid = _pointers.values.reduce((a, b) => a + b) / 2;
      _point(mid);
      final k = 3.0 * Store.instance.scrollSpeed / 2;
      final sign = Store.instance.naturalScroll ? 1.0 : -1.0;
      conn.scroll(-d.dx * k * sign, d.dy * k * sign);
    }
  }

  void up(PointerEvent e, {bool cancelled = false}) {
    final last = _pointers.remove(e.pointer) ?? e.localPosition;
    if (_pointers.isNotEmpty) return;
    _longPressTimer?.cancel();
    _markerTimer = Timer(const Duration(milliseconds: 900), () => marker.value = null);

    if (_dragging) {
      _point(last, force: true);
      conn.mouseButton('l', 'up');
      _dragging = false;
    } else if (!cancelled && !_longPressed && _maxPointers == 1 && _travel < 10 &&
        DateTime.now().difference(_downAt).inMilliseconds < 500) {
      // A second tap soon after and close to the first clicks the exact same spot (a real double-click).
      var at = _downPos;
      final prev = _lastTapPos;
      final now = DateTime.now();
      if (prev != null && now.difference(_lastTapAt).inMilliseconds < 400 && (at - prev).distance < 40) at = prev;
      _lastTapPos = at;
      _lastTapAt = now;
      _point(at, force: true);
      conn.mouseButton('l');
      _haptic();
    }
  }

  void dispose() {
    _longPressTimer?.cancel();
    _markerTimer?.cancel();
    marker.dispose();
    if (_dragging) conn.mouseButton('l', 'up');
  }
}

/// A ring drawn where the finger touched the PC picture, so you see the pointer move instantly even when
/// the picture itself takes a moment to update (Bluetooth).
class TouchMarker extends StatelessWidget {
  const TouchMarker({super.key, required this.touch});
  final DirectTouch touch;

  @override
  Widget build(BuildContext context) => IgnorePointer(
        child: ValueListenableBuilder<Offset?>(
          valueListenable: touch.marker,
          builder: (_, p, __) => p == null
              ? const SizedBox.shrink()
              : Stack(children: [
                  Positioned(
                    left: p.dx - 14,
                    top: p.dy - 14,
                    child: Container(
                      width: 28,
                      height: 28,
                      decoration: BoxDecoration(
                        shape: BoxShape.circle,
                        border: Border.all(color: Colors.white, width: 2),
                        color: const Color(0x334F8CFF),
                        boxShadow: const [BoxShadow(color: Colors.black54, blurRadius: 4)],
                      ),
                    ),
                  ),
                ]),
        ),
      );
}
