import 'package:flutter/material.dart';

import '../connection.dart';
import '../storage.dart';
import 'full_keyboard.dart';
import 'touchpad.dart';
import 'keyboard_panel.dart';

/// Whether the keyboard bar is showing. Shared by the keyboard button in the top bar, the fullscreen
/// menu bubble and the "text box clicked on the PC" pop-up.
class KeyboardController extends ChangeNotifier {
  bool shown = false;

  /// Open the phone's own keyboard too (when a text box was clicked), not just the bar.
  bool focusOnShow = false;
  int _focusTicks = 0;

  void toggle() {
    shown = !shown;
    focusOnShow = false; // the button only opens the bar; tap "Tap here to type" for the phone keyboard
    notifyListeners();
  }

  void showAndType() {
    focusOnShow = true;
    _focusTicks++;
    shown = true;
    notifyListeners();
  }

  void hide() {
    shown = false;
    notifyListeners();
  }
}

/// Shows the keyboard bar above a tab's content (touchpad, screen, extra screen).
class KeyboardDock extends StatefulWidget {
  const KeyboardDock({super.key, required this.conn, required this.controller, required this.child});
  final PcConnection conn;
  final KeyboardController controller;
  final Widget child;

  @override
  State<KeyboardDock> createState() => _KeyboardDockState();
}

class _KeyboardDockState extends State<KeyboardDock> {
  final _kb = GlobalKey<QuickKeyboardState>();
  int _seenTicks = 0;

  @override
  void initState() {
    super.initState();
    widget.conn.textFieldFocused.addListener(_onTextField);
    widget.controller.addListener(_onController);
    _seenTicks = widget.controller._focusTicks;
  }

  @override
  void dispose() {
    widget.conn.textFieldFocused.removeListener(_onTextField);
    widget.controller.removeListener(_onController);
    super.dispose();
  }

  /// A text box was clicked on the PC: show the bar and the phone keyboard (setting "Show keyboard").
  void _onTextField() {
    if (!mounted || Store.instance.textBoxAction == TextBoxAction.nothing) return;
    widget.controller.showAndType();
  }

  void _onController() {
    if (!mounted) return;
    final c = widget.controller;
    if (!c.shown) FocusManager.instance.primaryFocus?.unfocus();
    // Already showing and asked to type: open the phone keyboard on the existing bar.
    if (c.shown && c._focusTicks != _seenTicks && _kb.currentState != null) _kb.currentState!.open();
    _seenTicks = c._focusTicks;
    setState(() {});
  }

  @override
  Widget build(BuildContext context) {
    final c = widget.controller;
    return Column(children: [
      AnimatedSize(
        duration: const Duration(milliseconds: 180),
        child: c.shown
            ? Padding(
                padding: const EdgeInsets.fromLTRB(8, 8, 8, 8),
                child: QuickKeyboard(key: _kb, conn: widget.conn, autofocus: c.focusOnShow, onClose: c.hide),
              )
            : const SizedBox(width: double.infinity),
      ),
      Expanded(child: widget.child),
    ]);
  }
}


/// The keyboard over the PC picture (Screen and Extra screen tabs): a bar you can drag anywhere, so the picture
/// keeps its full size. In full screen it can also show a touchpad panel next to the picture (picture | divider |
/// touchpad side by side when the phone is sideways, stacked when it's upright); drag the divider to resize.
class ScreenKeyboard extends StatefulWidget {
  const ScreenKeyboard({super.key, required this.conn, required this.controller, required this.child, this.panel = false});
  final PcConnection conn;
  final KeyboardController controller;
  final Widget child;

  /// Full screen: offer the touchpad panel.
  final bool panel;

  /// Full-screen touchpad hidden (the arrow tab on the edge shows it). Shared with the round menu's
  /// "Show / Hide touchpad". Starts hidden unless "Show the touchpad when entering full screen" is on.
  static final panelHidden = ValueNotifier<bool>(true);

  @override
  State<ScreenKeyboard> createState() => _ScreenKeyboardState();
}

class _ScreenKeyboardState extends State<ScreenKeyboard> {
  final _kb = GlobalKey<QuickKeyboardState>();
  // Keeps the picture (and its video stream) alive while the keyboard or the touchpad panel comes and goes.
  final _pictureKey = GlobalKey();
  int _seenTicks = 0;
  double? _ratio; // while dragging the divider
  Offset _kbPos = const Offset(8, 8); // floating bar: from the bottom-left corner

  static const _divider = 14.0;

  bool get _hidden => ScreenKeyboard.panelHidden.value;
  double _overDrag = 0;

  void _hide() {
    // The keyboard inside the panel goes with it: reopening the panel shows just the touchpad.
    if (_kbInPanel && widget.controller.shown) widget.controller.hide();
    _ratio = null;
    _overDrag = 0;
    ScreenKeyboard.panelHidden.value = true;
  }

  void _show() {
    _ratio = null; // back at the size from Settings
    ScreenKeyboard.panelHidden.value = false;
  }

  void _onPanelHidden() {
    if (mounted) setState(() {});
  }

  @override
  void initState() {
    super.initState();
    widget.conn.textFieldFocused.addListener(_onTextField);
    widget.controller.addListener(_onController);
    Store.instance.addListener(_onStore);
    _seenTicks = widget.controller._focusTicks;
    if (widget.panel) ScreenKeyboard.panelHidden.value = !Store.instance.splitPanel;
    ScreenKeyboard.panelHidden.addListener(_onPanelHidden);
  }

  @override
  void dispose() {
    widget.conn.textFieldFocused.removeListener(_onTextField);
    widget.controller.removeListener(_onController);
    Store.instance.removeListener(_onStore);
    ScreenKeyboard.panelHidden.removeListener(_onPanelHidden);
    super.dispose();
  }

  void _onStore() {
    if (mounted) setState(() {});
  }

  void _onTextField() {
    if (!mounted || Store.instance.textBoxAction == TextBoxAction.nothing) return;
    widget.controller.showAndType();
  }

  void _onController() {
    if (!mounted) return;
    final c = widget.controller;
    if (!c.shown) FocusManager.instance.primaryFocus?.unfocus();
    if (c.shown && c._focusTicks != _seenTicks && _kb.currentState != null) _kb.currentState!.open();
    _seenTicks = c._focusTicks;
    setState(() {});
  }

  bool get _panelOn => widget.panel; // full screen: the touchpad is always there (shown or behind its arrow)
  bool get _kbInPanel => _panelOn && !_hidden && !Store.instance.floatingKeyboard;

  Widget _keyboard() => Store.instance.builtInKeyboard
      ? FullKeyboard(conn: widget.conn, onClose: widget.controller.hide) // never opens the phone's keyboard
      : QuickKeyboard(key: _kb, conn: widget.conn, autofocus: widget.controller.focusOnShow, onClose: widget.controller.hide);

  Widget _edgeTab(IconData icon, bool wide) => Material(
        color: const Color(0xCC22252C),
        borderRadius: wide
            ? const BorderRadius.horizontal(left: Radius.circular(12))
            : const BorderRadius.vertical(top: Radius.circular(12)),
        child: InkWell(
          onTap: _show,
          child: SizedBox(
            width: wide ? 28 : 64,
            height: wide ? 64 : 28,
            child: Icon(icon, color: Colors.white, semanticLabel: 'Show touchpad'),
          ),
        ),
      );

  @override
  Widget build(BuildContext context) {
    final c = widget.controller;
    return LayoutBuilder(builder: (context, box) {
      final picture = KeyedSubtree(key: _pictureKey, child: widget.child);
      Widget content = picture;
      final wide = box.maxWidth >= box.maxHeight;
      if (_panelOn && _hidden) {
        // The arrow tab on the edge where the panel was.
        content = Stack(children: [
          Positioned.fill(child: picture),
          if (wide)
            Positioned(right: 0, top: 0, bottom: 0, child: Center(child: _edgeTab(Icons.chevron_left, wide)))
          else
            Positioned(left: 0, right: 0, bottom: 0, child: Center(child: _edgeTab(Icons.expand_less, wide))),
        ]);
      }
      if (_panelOn && !_hidden) {
        final total = (wide ? box.maxWidth : box.maxHeight) - _divider;
        final ratio = _ratio ?? Store.instance.splitRatio;
        var first = total * ratio;
        // The keyboard is in the panel: make room for all of it (plus some touchpad), whatever the size.
        if (_kbInPanel && c.shown) {
          final needed = wide ? 330.0 : (Store.instance.builtInKeyboard ? 290 * Store.instance.keyboardScale : 120) + 130;
          first = first.clamp(0.0, (total - needed).clamp(total * 0.25, total));
        }
        final panel = Theme(
          data: ThemeData(useMaterial3: true, brightness: Brightness.dark, colorSchemeSeed: const Color(0xFF4F8CFF)),
          child: Container(
            color: const Color(0xFF15171C),
            padding: const EdgeInsets.all(6),
            child: Stack(children: [
              Column(children: [
                if (_kbInPanel && c.shown) ...[_keyboard(), const SizedBox(height: 6)],
                Expanded(child: Touchpad(conn: widget.conn, compact: true, onKeyboard: c.toggle)),
              ]),
              // Corner button: hide the panel (the arrow on the edge brings it back).
              Positioned(
                top: 0,
                right: 0,
                child: IconButton(
                  tooltip: 'Hide touchpad',
                  visualDensity: VisualDensity.compact,
                  icon: Icon(wide ? Icons.chevron_right : Icons.expand_more, color: Colors.white54),
                  onPressed: _hide,
                ),
              ),
            ]),
          ),
        );
        final divider = GestureDetector(
          behavior: HitTestBehavior.opaque,
          onPanUpdate: (d) => setState(() {
            final raw = (_ratio ?? Store.instance.splitRatio) + (wide ? d.delta.dx : d.delta.dy) / total;
            // Dragging on past the smallest touchpad hides it (on purpose, with an arrow to bring it back).
            _overDrag = raw > Store.splitMax ? _overDrag + (raw - Store.splitMax) : 0;
            _ratio = raw.clamp(Store.splitMin, Store.splitMax);
          }),
          onPanEnd: (_) {
            if (_overDrag > 0.04) {
              _hide();
              return;
            }
            if (_ratio != null) Store.instance.splitRatio = _ratio!;
            _ratio = null;
            _overDrag = 0;
          },
          child: Container(
            width: wide ? _divider : double.infinity,
            height: wide ? double.infinity : _divider,
            color: const Color(0xFF22252C),
            alignment: Alignment.center,
            child: Container(
              width: wide ? 4 : 36,
              height: wide ? 36 : 4,
              decoration: BoxDecoration(color: Colors.white38, borderRadius: BorderRadius.circular(2)),
            ),
          ),
        );
        content = wide
            ? Row(children: [SizedBox(width: first, child: picture), divider, Expanded(child: panel)])
            : Column(children: [SizedBox(height: first, child: picture), divider, Expanded(child: panel)]);
      }
      final floating = c.shown && !_kbInPanel;
      if (!floating) return Stack(children: [Positioned.fill(child: content)]);

      // Floating keyboard bar, kept above the phone's own keyboard and inside the screen.
      final inset = MediaQuery.viewInsetsOf(context).bottom;
      final width = (box.maxWidth - 16).clamp(200.0, Store.instance.builtInKeyboard ? 680.0 : 520.0);
      final maxX = (box.maxWidth - width - 4).clamp(4.0, double.infinity);
      final maxY = (box.maxHeight - inset - (Store.instance.builtInKeyboard ? 280 : 150)).clamp(4.0, double.infinity);
      final pos = Offset(_kbPos.dx.clamp(4.0, maxX), _kbPos.dy.clamp(4.0, maxY));
      return Stack(children: [
        Positioned.fill(child: content),
        Positioned(
          left: pos.dx,
          bottom: inset + pos.dy,
          width: width,
          child: Column(mainAxisSize: MainAxisSize.min, children: [
            GestureDetector(
              behavior: HitTestBehavior.opaque,
              onPanUpdate: (d) => setState(() => _kbPos = Offset(pos.dx + d.delta.dx, pos.dy - d.delta.dy)),
              child: Container(
                height: 22,
                width: 80,
                alignment: Alignment.center,
                decoration: const BoxDecoration(
                  color: Colors.black54,
                  borderRadius: BorderRadius.vertical(top: Radius.circular(10)),
                ),
                child: const Icon(Icons.drag_handle, size: 18, color: Colors.white70),
              ),
            ),
            Opacity(opacity: 0.94, child: _keyboard()),
          ]),
        ),
      ]);
    });
  }
}
