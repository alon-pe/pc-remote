import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import '../connection.dart';
import '../storage.dart';
import 'keyboard_panel.dart' show showMoreKeys;

/// The app's own keyboard (setting "Built-in floating keyboard"): a full layout drawn over the PC picture, so
/// the phone's keyboard never opens and covers it.
///   - Letters are sent as keys, so they come out in the PC's current keyboard language (🌐 = Alt+Shift switches it).
///   - Digits and symbols are sent as text, so they're exact whatever the PC's layout.
///   - Shift / Ctrl / Alt / Win apply to the next key (Shift twice = caps lock).
class FullKeyboard extends StatefulWidget {
  const FullKeyboard({super.key, required this.conn, this.onClose});
  final PcConnection conn;
  final VoidCallback? onClose;

  @override
  State<FullKeyboard> createState() => _FullKeyboardState();
}

class _FullKeyboardState extends State<FullKeyboard> {
  bool _symbols = false;
  bool _shift = false, _caps = false;
  final Set<String> _mods = {};
  DateTime _lastShift = DateTime.fromMillisecondsSinceEpoch(0);

  PcConnection get _c => widget.conn;

  void _haptic() {
    if (Store.instance.haptics) HapticFeedback.selectionClick();
  }

  void _letter(String l) {
    final mods = [..._mods, if (_shift || _caps) 'shift'];
    _c.key(l, mods);
    _afterKey();
  }

  void _text(String t) {
    if (_mods.isNotEmpty) {
      _c.key(t, _mods.toList()); // e.g. Ctrl + digit
    } else {
      _c.typeText(t);
    }
    _afterKey();
  }

  void _named(String k) {
    _c.key(k, [..._mods, if (_shift) 'shift']);
    _afterKey();
  }

  void _afterKey() {
    _haptic();
    if (_shift || _mods.isNotEmpty) setState(() { _shift = false; _mods.clear(); });
  }

  void _toggleShift() {
    final now = DateTime.now();
    setState(() {
      if (now.difference(_lastShift).inMilliseconds < 350) {
        _caps = !_caps;
        _shift = false;
      } else if (_caps) {
        _caps = false;
      } else {
        _shift = !_shift;
      }
    });
    _lastShift = now;
    _haptic();
  }

  void _toggleMod(String m) {
    setState(() => _mods.contains(m) ? _mods.remove(m) : _mods.add(m));
    _haptic();
  }

  @override
  Widget build(BuildContext context) {
    final scale = Store.instance.keyboardScale;
    final upper = _shift || _caps;
    final keyH = 40.0 * scale;
    Widget row(List<Widget> keys) => Padding(
          padding: const EdgeInsets.symmetric(vertical: 2),
          child: SizedBox(height: keyH, child: Row(children: keys)),
        );
    Widget letters(String s) => row([for (final ch in s.split('')) _K(upper ? ch.toUpperCase() : ch, onTap: () => _letter(ch))]);
    Widget texts(String s) => row([for (final ch in s.split('')) _K(ch, onTap: () => _text(ch))]);

    final rows = _symbols
        ? [
            texts('!@#\$%^&*()'),
            texts('-_=+[]{}\\|'),
            texts(';:\'",./?`~'),
            row([
              _K('Tab', flex: 3, onTap: () => _named('tab')),
              _K('Esc', flex: 3, onTap: () => _named('esc')),
              _K('<', flex: 2, onTap: () => _text('<')),
              _K('>', flex: 2, onTap: () => _text('>')),
              _K('Del', flex: 3, repeat: true, onTap: () => _named('delete')),
              _K('', icon: Icons.backspace_outlined, flex: 3, repeat: true, onTap: () => _named('backspace')),
            ]),
          ]
        : [
            texts('1234567890'),
            letters('qwertyuiop'),
            row([const Spacer(), for (final ch in 'asdfghjkl'.split('')) _K(upper ? ch.toUpperCase() : ch, onTap: () => _letter(ch)), const Spacer()]),
            row([
              _K('', icon: _caps ? Icons.keyboard_capslock : Icons.arrow_upward, flex: 3, active: _shift || _caps, onTap: _toggleShift),
              for (final ch in 'zxcvbnm'.split('')) _K(upper ? ch.toUpperCase() : ch, onTap: () => _letter(ch), flex: 2),
              _K('', icon: Icons.backspace_outlined, flex: 3, repeat: true, onTap: () => _named('backspace')),
            ]),
          ];

    return Material(
      color: Theme.of(context).colorScheme.surfaceContainer.withValues(alpha: 0.96),
      borderRadius: BorderRadius.circular(14),
      child: Padding(
        padding: const EdgeInsets.fromLTRB(4, 2, 4, 4),
        child: Column(mainAxisSize: MainAxisSize.min, children: [
          Row(children: [
            TextButton.icon(
              icon: const Icon(Icons.bolt, size: 18),
              label: const Text('Shortcuts'),
              onPressed: () => showMoreKeys(context, _c),
            ),
            IconButton(tooltip: 'Smaller', visualDensity: VisualDensity.compact, icon: const Icon(Icons.remove, size: 18),
                onPressed: () => setState(() => Store.instance.keyboardScale -= 0.1)),
            IconButton(tooltip: 'Bigger', visualDensity: VisualDensity.compact, icon: const Icon(Icons.add, size: 18),
                onPressed: () => setState(() => Store.instance.keyboardScale += 0.1)),
            const Spacer(),
            if (widget.onClose != null)
              IconButton(tooltip: 'Hide keyboard', visualDensity: VisualDensity.compact, icon: const Icon(Icons.keyboard_hide, size: 20), onPressed: widget.onClose),
          ]),
          ...rows,
          row([
            _K(_symbols ? 'ABC' : '?123', flex: 3, onTap: () => setState(() => _symbols = !_symbols)),
            _K('Ctrl', flex: 3, active: _mods.contains('ctrl'), onTap: () => _toggleMod('ctrl')),
            _K('Alt', flex: 3, active: _mods.contains('alt'), onTap: () => _toggleMod('alt')),
            // PC keyboard language: Alt+Shift, Windows' default shortcut to the next language.
            _K('', icon: Icons.language, flex: 2, onTap: () { _c.key('shift', ['alt']); _haptic(); }),
            _K('Space', flex: 8, onTap: () => _named('space')),
            _K('', icon: Icons.keyboard_arrow_left, flex: 2, repeat: true, onTap: () => _named('left')),
            _K('', icon: Icons.keyboard_arrow_right, flex: 2, repeat: true, onTap: () => _named('right')),
            _K('', icon: Icons.keyboard_return, flex: 3, onTap: () => _named('enter')),
          ]),
        ]),
      ),
    );
  }
}

/// One key; holds repeat for Backspace / arrows.
class _K extends StatefulWidget {
  const _K(this.label, {required this.onTap, this.icon, this.flex = 2, this.active = false, this.repeat = false});
  final String label;
  final IconData? icon;
  final int flex;
  final bool active, repeat;
  final VoidCallback onTap;

  @override
  State<_K> createState() => _KState();
}

class _KState extends State<_K> {
  Timer? _hold;
  bool _down = false;

  void _start() {
    setState(() => _down = true);
    widget.onTap();
    if (widget.repeat) {
      _hold = Timer(const Duration(milliseconds: 400), () {
        _hold = Timer.periodic(const Duration(milliseconds: 60), (_) => widget.onTap());
      });
    }
  }

  void _stop() {
    _hold?.cancel();
    _hold = null;
    if (mounted) setState(() => _down = false);
  }

  @override
  void dispose() {
    _hold?.cancel();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    final bg = widget.active ? scheme.primary : (_down ? scheme.surfaceContainerHighest : scheme.surfaceContainerHigh);
    final fg = widget.active ? scheme.onPrimary : scheme.onSurface;
    return Expanded(
      flex: widget.flex,
      child: Padding(
        padding: const EdgeInsets.symmetric(horizontal: 2),
        child: Listener(
          onPointerDown: (_) => _start(),
          onPointerUp: (_) => _stop(),
          onPointerCancel: (_) => _stop(),
          child: Container(
            alignment: Alignment.center,
            decoration: BoxDecoration(color: bg, borderRadius: BorderRadius.circular(8)),
            child: widget.icon != null
                ? Icon(widget.icon, size: 18, color: fg)
                : Text(widget.label, style: TextStyle(color: fg, fontSize: 15, fontWeight: FontWeight.w500)),
          ),
        ),
      ),
    );
  }
}
