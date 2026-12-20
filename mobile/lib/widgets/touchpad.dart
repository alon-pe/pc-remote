import 'dart:math' as math;

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import '../connection.dart';
import '../storage.dart';

/// Laptop-style touchpad.
///   1 finger drag  → move pointer          tap → left click
///   tap, then drag → drag (hold left)      2 finger tap → right click
///   2 finger drag  → scroll                3 finger tap → middle click
class Touchpad extends StatefulWidget {
  const Touchpad({super.key, required this.conn, this.showButtons = true, this.compact = false, this.onKeyboard});

  final PcConnection conn;
  final bool showButtons;
  final bool compact;

  /// Shows a small keyboard button between Left and Right that calls this (full-screen touchpad panel).
  final VoidCallback? onKeyboard;

  @override
  State<Touchpad> createState() => _TouchpadState();
}

class _TouchpadState extends State<Touchpad> {
  static const _tapTime = Duration(milliseconds: 220);
  static const _tapSlop = 12.0;
  static const _dragAfterTap = Duration(milliseconds: 280);

  final Map<int, Offset> _pointers = {};
  int _maxPointers = 0;
  double _travel = 0;
  DateTime _downAt = DateTime.now();
  DateTime? _lastTapAt;
  bool _tapThenHold = false;
  bool _dragging = false;
  bool _leftHeld = false;

  // Three fingers: down = minimise all, up = bring them back (or Task view), left / right = app switcher
  // (Alt held; keep sliding to move through the apps, lift to switch).
  Offset _swipe = Offset.zero;
  int _swipeMode = 0; // 0 nothing yet, 1 done (one-shot), 2 app switcher open

  PcConnection get _c => widget.conn;
  Store get _s => Store.instance;

  void _haptic() {
    if (_s.haptics) HapticFeedback.selectionClick();
  }

  void _down(PointerDownEvent e) {
    if (_pointers.isEmpty) {
      _downAt = DateTime.now();
      _travel = 0;
      _maxPointers = 0;
      _swipe = Offset.zero;
      _swipeMode = 0;
      _tapThenHold = _lastTapAt != null && _downAt.difference(_lastTapAt!) < _dragAfterTap;
    }
    _pointers[e.pointer] = e.localPosition;
    _maxPointers = math.max(_maxPointers, _pointers.length);
  }

  void _move(PointerMoveEvent e) {
    final prev = _pointers[e.pointer];
    if (prev == null) return;
    final d = e.localPosition - prev;
    _pointers[e.pointer] = e.localPosition;
    _travel += d.distance;

    if (_pointers.length == 1 && _maxPointers == 1) {
      if (_tapThenHold && !_dragging && _travel > 6) {
        _dragging = true;
        _c.mouseButton('l', 'down');
        _haptic();
      }
      // Pointer acceleration: slow movements are precise, fast flicks cover the screen.
      final speed = math.min(d.distance, 40.0);
      final factor = _s.sensitivity * (1.0 + 0.06 * speed);
      _c.move(d.dx * factor, d.dy * factor);
    } else if (_pointers.length >= 3) {
      _threeFinger(d / _pointers.length.toDouble());
    } else if (_pointers.length == 2 && _maxPointers == 2) {
      // Each finger reports its own move; halve so two fingers scroll like one.
      final k = 3.0 * _s.scrollSpeed / 2;
      final sign = _s.naturalScroll ? 1.0 : -1.0;
      _c.scroll(-d.dx * k * sign, d.dy * k * sign);
    }
  }

  static const _swipeStart = 45.0, _switcherStep = 70.0;

  void _threeFinger(Offset d) {
    if (_swipeMode == 1) return;
    _swipe += d;
    if (_swipeMode == 0) {
      if (_swipe.distance < _swipeStart) return;
      final horizontal = _swipe.dx.abs() > _swipe.dy.abs();
      if (horizontal) {
        // App switcher: Alt held, Tab (or Shift+Tab to go left) opens it on the next app.
        _c.keyDown('alt');
        _c.key('tab', _swipe.dx < 0 ? ['shift'] : const []);
        _swipeMode = 2;
      } else if (_swipe.dy > 0) {
        _c.key('m', ['win']); // minimise all
        _swipeMode = 1;
      } else {
        if (_s.threeUpTaskView) {
          _c.key('tab', ['win']);
        } else {
          _c.key('m', ['win', 'shift']); // bring back what Win+M minimised
        }
        _swipeMode = 1;
      }
      _swipe = Offset.zero;
      _haptic();
      return;
    }
    // Switcher open: every further step moves the selection (rows too).
    if (_swipe.dx.abs() >= _switcherStep) {
      _c.key(_swipe.dx > 0 ? 'right' : 'left');
      _swipe = Offset(0, _swipe.dy);
      _haptic();
    }
    if (_swipe.dy.abs() >= _switcherStep) {
      _c.key(_swipe.dy > 0 ? 'down' : 'up');
      _swipe = Offset(_swipe.dx, 0);
      _haptic();
    }
  }

  void _endThreeFinger() {
    if (_swipeMode == 2) _c.keyUp('alt'); // lifting the fingers switches to the selected app
    _swipeMode = 0;
  }

  void _up(PointerUpEvent e) {
    _pointers.remove(e.pointer);
    if (_pointers.isNotEmpty) return;
    _endThreeFinger();
    if (_maxPointers >= 3 && _swipe != Offset.zero && _travel > _tapSlop * _maxPointers) {
      _tapThenHold = false;
      return; // a swipe, not a tap
    }

    final quick = DateTime.now().difference(_downAt) < _tapTime && _travel < _tapSlop * _maxPointers;
    if (_dragging) {
      _c.mouseButton('l', 'up');
      _dragging = false;
    } else if (quick) {
      switch (_maxPointers) {
        case 1:
          _c.mouseButton('l');
          _lastTapAt = DateTime.now();
        case 2:
          _c.mouseButton('r');
        default:
          _c.mouseButton('m');
      }
      _haptic();
    }
    _tapThenHold = false;
  }

  void _cancel(PointerCancelEvent e) {
    _pointers.remove(e.pointer);
    if (_pointers.isEmpty) _endThreeFinger();
    if (_pointers.isEmpty && _dragging) {
      _c.mouseButton('l', 'up');
      _dragging = false;
    }
  }

  @override
  void dispose() {
    if (_dragging || _leftHeld) _c.mouseButton('l', 'up');
    if (_swipeMode == 2) _c.keyUp('alt');
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    final pad = Listener(
      behavior: HitTestBehavior.opaque,
      onPointerDown: _down,
      onPointerMove: _move,
      onPointerUp: _up,
      onPointerCancel: _cancel,
      child: Container(
        decoration: BoxDecoration(
          color: scheme.surfaceContainerHighest.withValues(alpha: 0.5),
          borderRadius: BorderRadius.circular(20),
          border: Border.all(color: scheme.outlineVariant),
        ),
        alignment: Alignment.center,
        child: widget.compact
            ? null
            : Column(mainAxisSize: MainAxisSize.min, children: [
                Icon(Icons.touch_app_outlined, size: 40, color: scheme.outline.withValues(alpha: 0.5)),
                const SizedBox(height: 8),
                Text(
                  'Tap to click  ·  Two fingers to scroll or right-click\nTap then drag to drag  ·  Three fingers: switch apps / desktop',
                  textAlign: TextAlign.center,
                  style: TextStyle(color: scheme.outline.withValues(alpha: 0.7), fontSize: 12),
                ),
              ]),
      ),
    );

    if (!widget.showButtons) return pad;

    return Column(children: [
      Expanded(child: pad),
      const SizedBox(height: 8),
      SizedBox(
        height: widget.compact ? 44 : 64,
        child: Row(children: [
          Expanded(
            child: _MouseButton(
              label: '',
              onDown: () {
                _leftHeld = true;
                _c.mouseButton('l', 'down');
                _haptic();
              },
              onUp: () {
                _leftHeld = false;
                _c.mouseButton('l', 'up');
              },
            ),
          ),
          const SizedBox(width: 8),
          if (widget.onKeyboard != null) ...[
            SizedBox(
              width: widget.compact ? 48 : 64,
              child: IconButton.filledTonal(
                tooltip: 'Keyboard',
                icon: const Icon(Icons.keyboard),
                style: IconButton.styleFrom(shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(14))),
                onPressed: widget.onKeyboard,
              ),
            ),
            const SizedBox(width: 8),
          ],
          Expanded(
            child: _MouseButton(
              label: '',
              onDown: () {
                _c.mouseButton('r', 'down');
                _haptic();
              },
              onUp: () => _c.mouseButton('r', 'up'),
            ),
          ),
        ]),
      ),
    ]);
  }
}

class _MouseButton extends StatefulWidget {
  const _MouseButton({required this.label, required this.onDown, required this.onUp});
  final String label;
  final VoidCallback onDown, onUp;

  @override
  State<_MouseButton> createState() => _MouseButtonState();
}

class _MouseButtonState extends State<_MouseButton> {
  bool _pressed = false;

  void _set(bool v) {
    if (_pressed == v) return;
    setState(() => _pressed = v);
    v ? widget.onDown() : widget.onUp();
  }

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    // Listener (not GestureDetector) so the button can be held while another finger drags on the pad.
    return Listener(
      onPointerDown: (_) => _set(true),
      onPointerUp: (_) => _set(false),
      onPointerCancel: (_) => _set(false),
      child: AnimatedContainer(
        duration: const Duration(milliseconds: 80),
        decoration: BoxDecoration(
          color: _pressed ? scheme.primary.withValues(alpha: 0.35) : scheme.surfaceContainerHighest,
          borderRadius: BorderRadius.circular(16),
        ),
        alignment: Alignment.center,
        child: widget.label.isEmpty ? null : Text(widget.label, style: TextStyle(color: scheme.onSurfaceVariant, fontWeight: FontWeight.w600)),
      ),
    );
  }
}
