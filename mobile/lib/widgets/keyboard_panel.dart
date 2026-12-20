import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import '../connection.dart';
import '../storage.dart';
import 'shortcuts.dart';

/// Compact keyboard bar: whatever you type on the phone's own keyboard (any language, voice, emoji) goes
/// straight to the PC, plus one row of keys phones don't have. Everything else is under "More keys".
///
/// Used on the Keyboard tab, and popped up over the other tabs when you click a text box on the PC.
class QuickKeyboard extends StatefulWidget {
  const QuickKeyboard({super.key, required this.conn, this.autofocus = false, this.onClose});
  final PcConnection conn;
  final bool autofocus;

  /// Shows a close button that calls this (used when the bar pops up over another tab).
  final VoidCallback? onClose;

  @override
  State<QuickKeyboard> createState() => QuickKeyboardState();
}

class QuickKeyboardState extends State<QuickKeyboard> with WidgetsBindingObserver {
  // The hidden field always holds this text; any change to it is a keystroke we forward.
  static const _sentinel = '​​​​​​​​';

  final _live = TextEditingController(text: _sentinel);
  final _focus = FocusNode();
  final Set<String> _mods = {};
  bool _resetting = false;

  /// Word suggestions on (Settings): the field keeps the word being typed after the sentinel, so the phone
  /// keyboard can suggest and autocorrect it. [_word] is what the PC already has of that word.
  bool _suggest = Store.instance.typingSuggestions;
  String _word = '';

  PcConnection get _c => widget.conn;

  /// Opens the phone keyboard.
  void open() {
    _focus.requestFocus();
    SystemChannels.textInput.invokeMethod('TextInput.show');
  }

  @override
  void initState() {
    super.initState();
    _live.addListener(_onChanged);
    _focus.addListener(_updateTyping);
    WidgetsBinding.instance.addObserver(this);
    Store.instance.addListener(_onSettings);
    _reset();
    if (widget.autofocus) WidgetsBinding.instance.addPostFrameCallback((_) => mounted ? open() : null);
  }

  /// Typing on the PC with the phone keyboard open: shows the New line key (Shift+Enter) next to Shortcuts.
  bool _typing = false;

  void _updateTyping() {
    if (!mounted) return;
    final now = _focus.hasFocus && View.of(context).viewInsets.bottom > 0;
    if (now != _typing) setState(() => _typing = now);
  }

  // The phone keyboard opened or closed (it can close with Back while the field keeps focus).
  @override
  void didChangeMetrics() => _updateTyping();

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    Store.instance.removeListener(_onSettings);
    _live.dispose();
    _focus.dispose();
    super.dispose();
  }

  void _reset() {
    _word = '';
    _resetting = true;
    _live.value = const TextEditingValue(text: _sentinel, selection: TextSelection.collapsed(offset: _sentinel.length));
    _resetting = false;
  }

  void _onChanged() {
    if (_resetting) return;
    if (_suggest) return _onChangedWithWord();
    final v = _live.value;
    if (v.text == _sentinel) return;
    // Wait for IMEs (Chinese, Japanese, Korean...) to finish composing before sending.
    if (v.composing.isValid && !v.composing.isCollapsed) return;

    var common = 0;
    while (common < v.text.length && common < _sentinel.length && v.text[common] == _sentinel[common]) {
      common++;
    }
    final deleted = _sentinel.length - common;
    final inserted = v.text.substring(common).replaceAll('​', '');

    for (var i = 0; i < deleted; i++) {
      _key('backspace');
    }
    if (inserted.isNotEmpty) {
      if (_mods.isNotEmpty && inserted.length == 1) {
        _key(inserted.toLowerCase()); // e.g. Ctrl + c
      } else {
        _c.typeText(inserted);
      }
    }
    _reset();
  }

  /// With word suggestions: compares the field with what the PC has (sentinel + [_word]) and sends only the
  /// difference: backspaces for what went, then the new letters. A tapped suggestion or an autocorrected word
  /// arrives as one change, e.g. "helo" -> "hello ". A space, Enter or a combination ends the word.
  void _onChangedWithWord() {
    final d = wordDiff(_sentinel, _word, _live.value.text);
    if (d == null) return;
    for (var i = 0; i < d.backspaces; i++) {
      _key('backspace');
    }
    var endWord = d.word == null;
    if (d.insert.isNotEmpty) {
      if (_mods.isNotEmpty && d.insert.length == 1) {
        _key(d.insert.toLowerCase()); // e.g. Ctrl + c
        endWord = true;
      } else {
        _c.typeText(d.insert);
      }
    }
    if (endWord) {
      _reset();
    } else {
      _word = d.word!;
    }
  }

  void _onSettings() {
    final now = Store.instance.typingSuggestions;
    if (now == _suggest || !mounted) return;
    setState(() => _suggest = now);
    _reset();
  }

  /// Sends a key with whatever modifiers are toggled on, then releases them.
  void _key(String key) {
    // Windows never accepts Ctrl+Alt+Del from software: offer what that screen does instead.
    if (key == 'delete' && _mods.contains('ctrl') && _mods.contains('alt')) {
      setState(_mods.clear);
      showCtrlAltDel(context, _c);
      return;
    }
    _c.key(key, _mods.toList());
    if (_mods.isNotEmpty) setState(_mods.clear);
    if (Store.instance.haptics) HapticFeedback.selectionClick();
  }

  void _toggleMod(String m) => setState(() => _mods.contains(m) ? _mods.remove(m) : _mods.add(m));

  static const _modOrder = ['ctrl', 'alt', 'shift', 'win'];
  static String _modName(String m) => m == 'win' ? 'Win' : '${m[0].toUpperCase()}${m.substring(1)}';

  /// "Send" on the combination strip: presses just the held modifiers together (e.g. Alt+Shift).
  void _sendMods() {
    final held = _modOrder.where(_mods.contains).toList();
    if (held.isEmpty) return;
    _c.key(held.last, held.sublist(0, held.length - 1));
    setState(_mods.clear);
    if (Store.instance.haptics) HapticFeedback.selectionClick();
  }

  /// Shortcuts panel; when it closes, the phone keyboard comes back only if it was open before.
  Future<void> _openShortcuts() async {
    final wasOpen = _focus.hasFocus;
    _focus.unfocus();
    await showMoreKeys(context, _c);
    if (!mounted) return;
    if (wasOpen) {
      open();
    } else {
      _focus.unfocus();
    }
  }

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    return Material(
      color: scheme.surfaceContainer,
      borderRadius: BorderRadius.circular(16),
      child: Padding(
        padding: const EdgeInsets.all(8),
        child: Column(mainAxisSize: MainAxisSize.min, children: [
          // ---- typing field
          Row(children: [
            Expanded(child: _liveField(scheme)),
            if (widget.onClose != null)
              IconButton(tooltip: 'Hide keyboard', icon: const Icon(Icons.keyboard_hide), onPressed: widget.onClose),
          ]),
          // ---- the combination being built: Ctrl + Alt + … with Send / clear
          if (_mods.isNotEmpty)
            Padding(
              padding: const EdgeInsets.only(top: 6),
              child: Row(children: [
                Icon(Icons.keyboard_command_key, size: 16, color: scheme.primary),
                const SizedBox(width: 6),
                Expanded(
                  child: Text('${_modOrder.where(_mods.contains).map(_modName).join(' + ')} + …',
                      style: TextStyle(color: scheme.primary, fontWeight: FontWeight.w600)),
                ),
                TextButton(onPressed: _sendMods, child: const Text('Send')),
                IconButton(
                  tooltip: 'Clear',
                  visualDensity: VisualDensity.compact,
                  icon: const Icon(Icons.close, size: 18),
                  onPressed: () => setState(_mods.clear),
                ),
              ]),
            ),
          const SizedBox(height: 8),
          // ---- one scrollable row: shortcuts | modifiers | essentials (arrows: Shortcuts › Arrows)
          SizedBox(
            height: 40,
            child: ListView(scrollDirection: Axis.horizontal, children: [
              _Key(icon: Icons.bolt, label: 'Shortcuts', onTap: _openShortcuts),
              // A new line without sending (chats send on Enter): Shift+Enter, close at hand while typing.
              if (_typing) _Key(icon: Icons.subdirectory_arrow_left, label: 'New line', onTap: () => _c.key('enter', const ['shift'])),
              const _Gap(),
              for (final m in const ['ctrl', 'alt', 'shift', 'win'])
                _Key(label: m == 'win' ? 'Win' : '${m[0].toUpperCase()}${m.substring(1)}', active: _mods.contains(m), onTap: () => _toggleMod(m)),
              const _Gap(),
              _Key(label: 'Esc', onTap: () => _key('esc')),
              _Key(label: 'Tab', onTap: () => _key('tab')),
              _Key(icon: Icons.backspace_outlined, repeat: true, onTap: () => _key('backspace')),
              _Key(label: 'Del', repeat: true, onTap: () => _key('delete')),
              _Key(icon: Icons.keyboard_return, onTap: () => _key('enter')),
            ]),
          ),
        ]),
      ),
    );
  }

  Widget _liveField(ColorScheme scheme) {
    return GestureDetector(
      onTap: open,
      child: ListenableBuilder(
        listenable: _focus,
        builder: (_, __) => Container(
          height: 46,
          padding: const EdgeInsets.symmetric(horizontal: 14),
          decoration: BoxDecoration(
            color: scheme.surfaceContainerHighest,
            borderRadius: BorderRadius.circular(12),
            border: Border.all(color: _focus.hasFocus ? scheme.primary : scheme.outlineVariant, width: _focus.hasFocus ? 2 : 1),
          ),
          child: Stack(alignment: Alignment.centerLeft, children: [
            // Invisible field that receives the phone keyboard's keystrokes.
            Opacity(
              opacity: 0,
              child: TextField(
                controller: _live,
                focusNode: _focus,
                autocorrect: _suggest,
                enableSuggestions: _suggest,
                enableIMEPersonalizedLearning: _suggest,
                keyboardType: TextInputType.multiline,
                textInputAction: TextInputAction.newline,
                maxLines: null,
                showCursor: false,
                enableInteractiveSelection: false,
                decoration: const InputDecoration(border: InputBorder.none, isCollapsed: true),
              ),
            ),
            IgnorePointer(
              child: Row(children: [
                Icon(Icons.keyboard, size: 20, color: _focus.hasFocus ? scheme.primary : scheme.outline),
                const SizedBox(width: 10),
                Expanded(
                  child: Text(
                    _focus.hasFocus
                        ? (_mods.isEmpty ? 'Typing goes straight to your PC' : 'Press a letter for ${_mods.join('+')}+…')
                        : 'Tap here to type on your PC',
                    overflow: TextOverflow.ellipsis,
                    style: TextStyle(color: _focus.hasFocus ? scheme.onSurface : scheme.outline),
                  ),
                ),
              ]),
            ),
          ]),
        ),
      ),
    );
  }
}

/// Everything that isn't on the quick row: shortcuts by subject (with your pinned ones and the last 5 used on
/// top), keys and function keys, plus a "write first, then send" box for long text.
Future<void> showMoreKeys(BuildContext context, PcConnection c) {
  // A panel sliding in from the right, over the picture (easy to see in full screen too); ✕ goes back.
  return showGeneralDialog(
    context: context,
    barrierDismissible: true,
    barrierLabel: 'Close shortcuts',
    barrierColor: Colors.black26,
    transitionDuration: const Duration(milliseconds: 200),
    pageBuilder: (ctx, _, __) {
      final size = MediaQuery.sizeOf(ctx);
      final width = size.width > size.height ? (size.width * 0.45).clamp(320.0, 520.0) : size.width * 0.92;
      return Align(
        alignment: Alignment.centerRight,
        child: SafeArea(
          child: Material(
            color: Theme.of(ctx).colorScheme.surfaceContainer,
            borderRadius: const BorderRadius.horizontal(left: Radius.circular(18)),
            clipBehavior: Clip.antiAlias,
            child: SizedBox(
              width: width,
              height: size.height,
              child: Column(children: [
                Padding(
                  padding: const EdgeInsets.fromLTRB(16, 6, 4, 4),
                  child: Row(children: [
                    Text('Shortcuts', style: Theme.of(ctx).textTheme.titleMedium),
                    const Spacer(),
                    IconButton(tooltip: 'Back to the keyboard', icon: const Icon(Icons.close), onPressed: () => Navigator.pop(ctx)),
                  ]),
                ),
                Expanded(
                  child: ShortcutsSheet(
                    conn: c,
                    ctrlAltDel: (bctx, conn) async => showCtrlAltDel(bctx, conn),
                    footer: _SendTextBox(conn: c),
                  ),
                ),
              ]),
            ),
          ),
        ),
      );
    },
    transitionBuilder: (ctx, anim, _, child) => SlideTransition(
      position: Tween(begin: const Offset(1, 0), end: Offset.zero).animate(CurvedAnimation(parent: anim, curve: Curves.easeOutCubic)),
      child: child,
    ),
  );
}

/// For long text or languages whose keyboards compose words: write it, then send it in one go.
class _SendTextBox extends StatefulWidget {
  const _SendTextBox({required this.conn});
  final PcConnection conn;

  @override
  State<_SendTextBox> createState() => _SendTextBoxState();
}

class _SendTextBoxState extends State<_SendTextBox> {
  final _ctrl = TextEditingController();

  @override
  void dispose() {
    _ctrl.dispose();
    super.dispose();
  }

  void _send() {
    if (_ctrl.text.isEmpty) return;
    widget.conn.typeText(_ctrl.text);
    _ctrl.clear();
  }

  @override
  Widget build(BuildContext context) => Padding(
        padding: EdgeInsets.fromLTRB(12, 4, 12, 12 + MediaQuery.of(context).viewInsets.bottom),
        child: TextField(
          controller: _ctrl,
          minLines: 1,
          maxLines: 3,
          textInputAction: TextInputAction.send,
          onSubmitted: (_) => _send(),
          decoration: InputDecoration(
            hintText: 'Write text, then send it to the PC',
            filled: true,
            isDense: true,
            border: OutlineInputBorder(borderRadius: BorderRadius.circular(12), borderSide: BorderSide.none),
            suffixIcon: IconButton(icon: const Icon(Icons.send), onPressed: _send),
          ),
        ),
      );
}

class _Gap extends StatelessWidget {
  const _Gap();
  @override
  Widget build(BuildContext context) => Center(
        child: Container(width: 1, height: 24, margin: const EdgeInsets.symmetric(horizontal: 6), color: Theme.of(context).colorScheme.outlineVariant),
      );
}


/// A key that fires on tap, optionally auto-repeating while held.
class _Key extends StatefulWidget {
  const _Key({this.label, this.icon, required this.onTap, this.active = false, this.repeat = false});
  final String? label;
  final IconData? icon;
  final VoidCallback onTap;
  final bool active;
  final bool repeat;

  @override
  State<_Key> createState() => _KeyState();
}

class _KeyState extends State<_Key> {
  Timer? _repeat;
  bool _pressed = false;

  // A key only acts on a real tap (or a still hold for repeating keys). If the finger starts dragging —
  // e.g. to scroll the row of keys — the scroll wins and nothing is pressed or toggled.
  void _highlight(bool v) {
    if (mounted && _pressed != v) setState(() => _pressed = v);
  }

  void _tap() {
    _highlight(false);
    widget.onTap();
  }

  void _startRepeat() {
    _highlight(true);
    widget.onTap();
    _repeat = Timer.periodic(const Duration(milliseconds: 60), (_) => widget.onTap());
  }

  void _stopRepeat() {
    _repeat?.cancel();
    _highlight(false);
  }

  @override
  void dispose() {
    _repeat?.cancel();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    final on = widget.active || _pressed;
    final fg = on ? scheme.onPrimary : scheme.onSurfaceVariant;
    return Padding(
      padding: const EdgeInsets.symmetric(horizontal: 2),
      child: GestureDetector(
        onTapDown: (_) => _highlight(true),
        onTapCancel: () => _highlight(false),
        onTap: _tap,
        onLongPressStart: widget.repeat ? (_) => _startRepeat() : null,
        onLongPressEnd: widget.repeat ? (_) => _stopRepeat() : null,
        onLongPressCancel: widget.repeat ? _stopRepeat : null,
        child: AnimatedContainer(
          duration: const Duration(milliseconds: 80),
          constraints: const BoxConstraints(minWidth: 44),
          padding: const EdgeInsets.symmetric(horizontal: 10),
          decoration: BoxDecoration(
            color: on ? scheme.primary : scheme.surfaceContainerHighest,
            borderRadius: BorderRadius.circular(10),
          ),
          alignment: Alignment.center,
          child: Row(mainAxisSize: MainAxisSize.min, children: [
            if (widget.icon != null) Icon(widget.icon, size: 20, color: fg),
            if (widget.icon != null && widget.label != null) const SizedBox(width: 4),
            if (widget.label != null)
              Text(widget.label!, maxLines: 1, style: TextStyle(fontSize: 13, fontWeight: FontWeight.w600, color: fg)),
          ]),
        ),
      ),
    );
  }
}

/// Ctrl+Alt+Del can't be sent by any app (Windows only accepts it from a real keyboard), so this offers
/// the same choices directly.
Future<void> showCtrlAltDel(BuildContext context, PcConnection c) {
  return showModalBottomSheet(
    context: context,
    showDragHandle: true,
    builder: (ctx) {
      final muted = Theme.of(ctx).colorScheme.outline;
      return SafeArea(
        child: Column(mainAxisSize: MainAxisSize.min, crossAxisAlignment: CrossAxisAlignment.start, children: [
          const Padding(
            padding: EdgeInsets.fromLTRB(20, 0, 20, 4),
            child: Text('Ctrl + Alt + Del', style: TextStyle(fontSize: 20, fontWeight: FontWeight.w600)),
          ),
          Padding(
            padding: const EdgeInsets.fromLTRB(20, 0, 20, 8),
            child: Text("Windows only accepts this from a real keyboard, so here's what it offers:", style: TextStyle(color: muted)),
          ),
          ListTile(
            leading: const Icon(Icons.lock_outline),
            title: const Text('Lock'),
            subtitle: const Text("Unlock it at the PC: Windows doesn't let the phone type on the lock screen."),
            onTap: () {
              Navigator.pop(ctx);
              c.power('lock');
            },
          ),
          ListTile(
            leading: const Icon(Icons.monitor_heart_outlined),
            title: const Text('Task Manager'),
            subtitle: const Text('Runs as administrator: the phone can only control it if PC Remote does too.'),
            onTap: () {
              Navigator.pop(ctx);
              c.power('taskmgr');
            },
          ),
          ListTile(
            leading: const Icon(Icons.logout),
            title: const Text('Sign out'),
            subtitle: const Text('Closes all your apps.'),
            onTap: () async {
              Navigator.pop(ctx);
              final sure = await showDialog<bool>(
                context: context,
                builder: (d) => AlertDialog(
                  title: const Text('Sign out of the PC?'),
                  content: const Text('All open apps will close, and unsaved work may be lost.'),
                  actions: [
                    TextButton(onPressed: () => Navigator.pop(d, false), child: const Text('Cancel')),
                    FilledButton(onPressed: () => Navigator.pop(d, true), child: const Text('Sign out')),
                  ],
                ),
              );
              if (sure == true) c.power('signout');
            },
          ),
          const SizedBox(height: 8),
        ]),
      );
    },
  );
}

/// Word suggestions (see QuickKeyboardState): what to send when the hidden field changes from
/// [sentinel]+[word] (what the PC has) to [now]. Null = no change. [word] in the result is the word kept in
/// the field afterwards, or null when it ends (a space or Enter, too long, or backspaced into the sentinel).
({int backspaces, String insert, String? word})? wordDiff(String sentinel, String word, String now) {
  final had = '$sentinel$word';
  if (now == had) return null;
  var common = 0;
  while (common < now.length && common < had.length && now[common] == had[common]) {
    common++;
  }
  final insert = now.substring(common).replaceAll('\u200B', '');
  final kept = now.startsWith(sentinel) ? now.substring(sentinel.length) : null;
  final ends = kept == null || kept.contains(RegExp(r'\s')) || kept.length > 40;
  return (backspaces: had.length - common, insert: insert, word: ends ? null : kept);
}
