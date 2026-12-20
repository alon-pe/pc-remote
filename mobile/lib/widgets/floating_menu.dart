import 'package:flutter/material.dart';

import '../storage.dart';

/// A small round button floating over a fullscreen PC picture. Drag it anywhere; tap it to open a panel
/// of options next to it, tap again (or tap an option that closes it) to hide.
class FloatingMenu extends StatefulWidget {
  const FloatingMenu({super.key, required this.child, required this.menu});

  /// The fullscreen content underneath.
  final Widget child;

  /// Builds the panel; call [close] to hide it (e.g. after picking something).
  final Widget Function(BuildContext context, VoidCallback close) menu;

  @override
  State<FloatingMenu> createState() => _FloatingMenuState();
}

class _FloatingMenuState extends State<FloatingMenu> {
  Offset _pos = const Offset(16, 16);
  bool _open = false;
  bool _dragged = false;

  static const _size = 44.0;

  @override
  Widget build(BuildContext context) {
    return LayoutBuilder(builder: (context, box) {
      // Keep the bubble on screen (e.g. after rotating).
      final pos = Offset(
        _pos.dx.clamp(4, (box.maxWidth - _size - 4).clamp(4, double.infinity)).toDouble(),
        _pos.dy.clamp(4, (box.maxHeight - _size - 4).clamp(4, double.infinity)).toDouble(),
      );
      final openRight = pos.dx < box.maxWidth / 2;
      final openDown = pos.dy < box.maxHeight / 2;

      return Stack(children: [
        Positioned.fill(child: widget.child),
        if (_open)
          // Tapping outside the panel closes it.
          Positioned.fill(child: GestureDetector(behavior: HitTestBehavior.opaque, onTap: () => setState(() => _open = false))),
        if (_open)
          Positioned(
            left: openRight ? pos.dx : null,
            right: openRight ? null : box.maxWidth - pos.dx - _size,
            top: openDown ? pos.dy + _size + 8 : null,
            bottom: openDown ? null : box.maxHeight - pos.dy + 8,
            child: ConstrainedBox(
              constraints: BoxConstraints(maxWidth: (box.maxWidth - 16).clamp(200, 380), maxHeight: box.maxHeight - _size - 32),
              child: Material(
                color: Colors.black.withValues(alpha: 0.85),
                borderRadius: BorderRadius.circular(16),
                child: SingleChildScrollView(
                  padding: const EdgeInsets.all(12),
                  child: Theme(
                    data: ThemeData(useMaterial3: true, brightness: Brightness.dark, colorSchemeSeed: const Color(0xFF4F8CFF)),
                    child: widget.menu(context, () => setState(() => _open = false)),
                  ),
                ),
              ),
            ),
          ),
        Positioned(
          left: pos.dx,
          top: pos.dy,
          child: GestureDetector(
            onPanStart: (_) => _dragged = false,
            onPanUpdate: (d) => setState(() {
              _dragged = true;
              _pos = pos + d.delta;
            }),
            onTap: () => setState(() => _open = !_open),
            child: AnimatedOpacity(
              duration: const Duration(milliseconds: 150),
              opacity: _open || _dragged ? 0.95 : Store.instance.menuOpacity, // setting
              child: Container(
                width: _size,
                height: _size,
                decoration: BoxDecoration(
                  color: Colors.black.withValues(alpha: 0.7),
                  shape: BoxShape.circle,
                  border: Border.all(color: Colors.white24),
                ),
                child: Icon(_open ? Icons.close : Icons.tune, color: Colors.white, size: 22),
              ),
            ),
          ),
        ),
      ]);
    });
  }
}

/// A full-width row button for the floating menu.
class MenuAction extends StatelessWidget {
  const MenuAction({super.key, required this.icon, required this.label, required this.onTap});
  final IconData icon;
  final String label;
  final VoidCallback onTap;

  @override
  Widget build(BuildContext context) => InkWell(
        borderRadius: BorderRadius.circular(10),
        onTap: onTap,
        child: Padding(
          padding: const EdgeInsets.symmetric(vertical: 10, horizontal: 6),
          child: Row(children: [
            Icon(icon, size: 20, color: Colors.white),
            const SizedBox(width: 12),
            Flexible(child: Text(label, style: const TextStyle(color: Colors.white))),
          ]),
        ),
      );
}
