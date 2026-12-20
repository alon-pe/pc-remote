import 'dart:async';
import 'dart:math' as math;

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import '../connection.dart';
import '../storage.dart';

/// One shortcut in the "More keys" sheet.
class Shortcut {
  const Shortcut(this.id, this.label, this.hint, this.group, this.run, {this.icon});
  final String id, label, hint, group;
  final IconData? icon;
  final void Function(BuildContext context, PcConnection c) run;
}

void _k(PcConnection c, String key, [List<String> mods = const []]) => c.key(key, mods);

/// Subjects, in the order of the filter chips.
const shortcutGroups = ['Arrows', 'Numbers', 'Editing', 'Windows and apps', 'Arrange windows', 'Browser', 'Media', 'System', 'Keys', 'F1–F12'];

/// Every shortcut, by subject. Ids are stable (they're saved as pins / recent).
List<Shortcut> allShortcuts(Future<void> Function(BuildContext, PcConnection) ctrlAltDel) => [
      // Editing
      Shortcut('copy', 'Copy', 'Ctrl+C', 'Editing', (_, c) => _k(c, 'c', ['ctrl'])),
      Shortcut('paste', 'Paste', 'Ctrl+V', 'Editing', (_, c) => _k(c, 'v', ['ctrl'])),
      Shortcut('cut', 'Cut', 'Ctrl+X', 'Editing', (_, c) => _k(c, 'x', ['ctrl'])),
      Shortcut('undo', 'Undo', 'Ctrl+Z', 'Editing', (_, c) => _k(c, 'z', ['ctrl'])),
      Shortcut('redo', 'Redo', 'Ctrl+Y', 'Editing', (_, c) => _k(c, 'y', ['ctrl'])),
      Shortcut('selall', 'Select all', 'Ctrl+A', 'Editing', (_, c) => _k(c, 'a', ['ctrl'])),
      Shortcut('find', 'Find', 'Ctrl+F', 'Editing', (_, c) => _k(c, 'f', ['ctrl'])),
      Shortcut('save', 'Save', 'Ctrl+S', 'Editing', (_, c) => _k(c, 's', ['ctrl'])),
      Shortcut('print', 'Print', 'Ctrl+P', 'Editing', (_, c) => _k(c, 'p', ['ctrl'])),
      // Windows and apps
      Shortcut('start', 'Start menu', 'Win', 'Windows and apps', (_, c) => _k(c, 'win')),
      Shortcut('taskview', 'Task view', 'Win+Tab', 'Windows and apps', (_, c) => _k(c, 'tab', ['win'])),
      Shortcut('lastapp', 'Switch app', 'Alt+Tab', 'Windows and apps', (_, c) => _k(c, 'tab', ['alt'])),
      Shortcut('desktop', 'Show desktop', 'Win+D', 'Windows and apps', (_, c) => _k(c, 'd', ['win'])),
      Shortcut('closeapp', 'Close app', 'Alt+F4', 'Windows and apps', (_, c) => _k(c, 'f4', ['alt'])),
      Shortcut('explorer', 'File Explorer', 'Win+E', 'Windows and apps', (_, c) => _k(c, 'e', ['win'])),
      Shortcut('run', 'Run', 'Win+R', 'Windows and apps', (_, c) => _k(c, 'r', ['win'])),
      Shortcut('settings', 'Settings', 'Win+I', 'Windows and apps', (_, c) => _k(c, 'i', ['win'])),
      Shortcut('search', 'Search', 'Win+S', 'Windows and apps', (_, c) => _k(c, 's', ['win'])),
      // Arrange windows (the window in front on the PC)
      Shortcut('snapl', 'Snap left', 'Win+←', 'Arrange windows', (_, c) => _k(c, 'left', ['win'])),
      Shortcut('snapr', 'Snap right', 'Win+→', 'Arrange windows', (_, c) => _k(c, 'right', ['win'])),
      Shortcut('max', 'Maximize', 'Win+↑', 'Arrange windows', (_, c) => _k(c, 'up', ['win'])),
      Shortcut('min', 'Minimize', 'Win+↓', 'Arrange windows', (_, c) => _k(c, 'down', ['win'])),
      Shortcut('scrl', '◀ Screen', 'Win+Shift+←', 'Arrange windows', (_, c) => _k(c, 'left', ['win', 'shift'])),
      Shortcut('scrr', 'Screen ▶', 'Win+Shift+→', 'Arrange windows', (_, c) => _k(c, 'right', ['win', 'shift'])),
      Shortcut('fullscr', 'Full screen', 'F11', 'Arrange windows', (_, c) => _k(c, 'f11')),
      // Browser
      Shortcut('newtab', 'New tab', 'Ctrl+T', 'Browser', (_, c) => _k(c, 't', ['ctrl'])),
      Shortcut('closetab', 'Close tab', 'Ctrl+W', 'Browser', (_, c) => _k(c, 'w', ['ctrl'])),
      Shortcut('reopentab', 'Reopen tab', 'Ctrl+Shift+T', 'Browser', (_, c) => _k(c, 't', ['ctrl', 'shift'])),
      Shortcut('nexttab', 'Next tab', 'Ctrl+Tab', 'Browser', (_, c) => _k(c, 'tab', ['ctrl'])),
      Shortcut('prevtab', 'Previous tab', 'Ctrl+Shift+Tab', 'Browser', (_, c) => _k(c, 'tab', ['ctrl', 'shift'])),
      Shortcut('refresh', 'Refresh', 'F5', 'Browser', (_, c) => _k(c, 'f5')),
      Shortcut('back', 'Back', 'Alt+←', 'Browser', (_, c) => _k(c, 'left', ['alt'])),
      Shortcut('forward', 'Forward', 'Alt+→', 'Browser', (_, c) => _k(c, 'right', ['alt'])),
      Shortcut('address', 'Address bar', 'Ctrl+L', 'Browser', (_, c) => _k(c, 'l', ['ctrl'])),
      // Media
      Shortcut('play', 'Play / pause', '', 'Media', (_, c) => _k(c, 'playpause'), icon: Icons.play_arrow),
      Shortcut('next', 'Next', '', 'Media', (_, c) => _k(c, 'nexttrack'), icon: Icons.skip_next),
      Shortcut('prev', 'Previous', '', 'Media', (_, c) => _k(c, 'prevtrack'), icon: Icons.skip_previous),
      Shortcut('volup', 'Volume up', '', 'Media', (_, c) => _k(c, 'volumeup'), icon: Icons.volume_up),
      Shortcut('voldown', 'Volume down', '', 'Media', (_, c) => _k(c, 'volumedown'), icon: Icons.volume_down),
      Shortcut('mute', 'Mute', '', 'Media', (_, c) => _k(c, 'mute'), icon: Icons.volume_off),
      // System
      Shortcut('lock', 'Lock PC', 'Win+L', 'System', (_, c) => c.power('lock')),
      Shortcut('taskmgr', 'Task Manager', 'Ctrl+Shift+Esc', 'System', (_, c) => _k(c, 'esc', ['ctrl', 'shift'])),
      Shortcut('cad', 'Ctrl+Alt+Del…', 'menu', 'System', (ctx, c) => ctrlAltDel(ctx, c)),
      Shortcut('shot', 'Screenshot', 'Win+Shift+S', 'System', (_, c) => _k(c, 's', ['win', 'shift'])),
      Shortcut('emoji', 'Emoji', 'Win+.', 'System', (_, c) => _k(c, '.', ['win'])),
      Shortcut('lang', 'Keyboard language', 'Win+Space', 'System', (_, c) => _k(c, 'space', ['win'])),
      Shortcut('clip', 'Clipboard history', 'Win+V', 'System', (_, c) => _k(c, 'v', ['win'])),
      Shortcut('project', 'Project', 'Win+P', 'System', (_, c) => _k(c, 'p', ['win'])),
      // Windows Settings pages (PC Remote 1.0.10+ opens them from a fixed list; hidden for older PCs)
      Shortcut('set_network', 'Network settings', 'Wi-Fi, VPN', 'System', (_, c) => c.openSettings('network'), icon: Icons.wifi),
      Shortcut('set_bluetooth', 'Bluetooth settings', 'Devices', 'System', (_, c) => c.openSettings('bluetooth'), icon: Icons.bluetooth),
      Shortcut('set_display', 'Display settings', 'Screens', 'System', (_, c) => c.openSettings('display'), icon: Icons.monitor),
      Shortcut('set_sound', 'Sound settings', 'Speakers', 'System', (_, c) => c.openSettings('sound'), icon: Icons.volume_up),
      // Keys
      for (final (id, label, key) in const [
        ('home', 'Home', 'home'), ('end', 'End', 'end'), ('pgup', 'PgUp', 'pageup'), ('pgdn', 'PgDn', 'pagedown'),
        ('ins', 'Insert', 'insert'), ('prtsc', 'PrtSc', 'printscreen'), ('caps', 'Caps Lock', 'capslock'),
        ('menu', 'Menu key', 'menu'), ('space', 'Space', 'space'),
      ])
        Shortcut(id, label, '', 'Keys', (_, c) => _k(c, key)),
      for (var i = 1; i <= 12; i++) Shortcut('f$i', 'F$i', '', 'F1–F12', (_, c) => _k(c, 'f$i')),
    ];

/// The "More keys" sheet: search, then tabs: ★ Pinned, Recent (the last 5 used), All and each subject.
/// Opens on Pinned when something is pinned, otherwise All.
/// Tap = send; long-press = pin / unpin.
class ShortcutsSheet extends StatefulWidget {
  const ShortcutsSheet({super.key, required this.conn, required this.ctrlAltDel, this.footer});
  final PcConnection conn;
  final Future<void> Function(BuildContext, PcConnection) ctrlAltDel;
  final Widget? footer;

  @override
  State<ShortcutsSheet> createState() => _ShortcutsSheetState();
}

class _ShortcutsSheetState extends State<ShortcutsSheet> {
  late final List<Shortcut> _all = allShortcuts(widget.ctrlAltDel)
      .where((s) => !s.id.startsWith('set_') || widget.conn.settingsPages)
      .toList();
  late String _group = Store.instance.pinnedShortcuts.isNotEmpty ? _pinnedTab : 'All';
  static const _pinnedTab = '★ Pinned', _recentTab = 'Recent';
  String _query = '';

  /// Search opens from the 🔍 at the start of the tabs (it takes no room until then).
  bool _searchOpen = false;
  final _search = TextEditingController();

  @override
  void dispose() {
    _search.dispose();
    super.dispose();
  }

  void _closeSearch() => setState(() {
        _searchOpen = false;
        _query = '';
        _search.clear();
      });

  Shortcut? _byId(String id) => _all.where((s) => s.id == id).firstOrNull;

  void _run(Shortcut s) {
    s.run(context, widget.conn);
    if (Store.instance.haptics) HapticFeedback.selectionClick();
    Store.instance.noteShortcutUsed(s.id);
    setState(() {});
  }

  void _togglePin(Shortcut s) {
    final pinned = Store.instance.togglePinnedShortcut(s.id);
    HapticFeedback.mediumImpact();
    ScaffoldMessenger.maybeOf(context)?.showSnackBar(
      SnackBar(content: Text(pinned ? 'Pinned "${s.label}"' : 'Unpinned "${s.label}"'), duration: const Duration(seconds: 1)),
    );
    setState(() {});
  }

  Widget _tile(Shortcut s, {bool compact = false}) {
    final scheme = Theme.of(context).colorScheme;
    final pinned = Store.instance.pinnedShortcuts.contains(s.id);
    return Material(
      color: scheme.surfaceContainerHigh,
      borderRadius: BorderRadius.circular(12),
      child: InkWell(
        borderRadius: BorderRadius.circular(12),
        onTap: () => _run(s),
        onLongPress: () => _togglePin(s),
        child: Padding(
          padding: EdgeInsets.symmetric(horizontal: 10, vertical: compact ? 6 : 8),
          child: Column(mainAxisSize: MainAxisSize.min, mainAxisAlignment: MainAxisAlignment.center, children: [
            Row(mainAxisSize: MainAxisSize.min, children: [
              if (s.icon != null) Icon(s.icon, size: 18),
              if (s.icon != null) const SizedBox(width: 4),
              Flexible(child: Text(s.label, maxLines: 1, overflow: TextOverflow.ellipsis, style: const TextStyle(fontWeight: FontWeight.w600))),
              if (pinned && !compact) Padding(padding: const EdgeInsets.only(left: 4), child: Icon(Icons.push_pin, size: 12, color: scheme.primary)),
            ]),
            if (s.hint.isNotEmpty && !compact)
              Text(s.hint, maxLines: 1, overflow: TextOverflow.ellipsis, style: TextStyle(fontSize: 11, color: scheme.outline)),
          ]),
        ),
      ),
    );
  }

  @override
  Widget build(BuildContext context) {
    final s = Store.instance;
    final pinned = s.pinnedShortcuts.map(_byId).whereType<Shortcut>().toList();
    final recent = s.recentShortcuts.map(_byId).whereType<Shortcut>().take(5).toList();
    final q = _query.trim().toLowerCase();
    final List<Shortcut> shown = q.isNotEmpty
        ? _all.where((x) => x.label.toLowerCase().contains(q) || x.hint.toLowerCase().contains(q) || x.group.toLowerCase().contains(q)).toList()
        : _group == _pinnedTab
            ? pinned
            : _group == _recentTab
                ? recent
                : _all.where((x) => _group == 'All' || x.group == _group).toList();
    final empty = q.isEmpty && shown.isEmpty && (_group == _pinnedTab || _group == _recentTab);

    final pads = q.isEmpty && (_group == 'Arrows' || _group == 'Numbers' || _group == 'Media');
    return Column(children: [
      if (_searchOpen)
        Padding(
          padding: const EdgeInsets.fromLTRB(16, 0, 16, 8),
          child: TextField(
            controller: _search,
            autofocus: true,
            decoration: InputDecoration(
              isDense: true,
              prefixIcon: const Icon(Icons.search),
              suffixIcon: IconButton(tooltip: 'Close search', icon: const Icon(Icons.close), onPressed: _closeSearch),
              hintText: 'Find a shortcut (e.g. "tab", "screen")',
              border: const OutlineInputBorder(),
            ),
            onChanged: (v) => setState(() => _query = v),
          ),
        )
      else
        SizedBox(
          height: 44,
          child: ListView(
            scrollDirection: Axis.horizontal,
            padding: const EdgeInsets.only(left: 8, right: 16),
            children: [
              IconButton(
                tooltip: 'Find a shortcut',
                icon: const Icon(Icons.search),
                visualDensity: VisualDensity.compact,
                onPressed: () => setState(() => _searchOpen = true),
              ),
              for (final g in [_pinnedTab, _recentTab, 'All', ...shortcutGroups])
                Padding(
                  padding: const EdgeInsets.only(right: 6),
                  child: ChoiceChip(label: Text(g), selected: _group == g, onSelected: (_) => setState(() => _group = g)),
                ),
            ],
          ),
        ),
      Expanded(
        child: q.isEmpty && _group == 'Arrows'
            ? _ArrowPad(conn: widget.conn)
            : q.isEmpty && _group == 'Numbers'
                ? _NumberPad(conn: widget.conn)
                : q.isEmpty && _group == 'Media'
                    ? _MediaPad(conn: widget.conn)
                    : empty
                        ? Center(
                            child: Padding(
                              padding: const EdgeInsets.all(24),
                              child: Text(
                                _group == _pinnedTab
                                    ? 'Nothing pinned yet.\nLong-press any shortcut to pin it here.'
                                    : 'Shortcuts you use show up here.',
                                textAlign: TextAlign.center,
                                style: TextStyle(color: Theme.of(context).colorScheme.outline),
                              ),
                            ),
                          )
                        : GridView.builder(
                    padding: const EdgeInsets.fromLTRB(16, 8, 16, 8),
                    gridDelegate: const SliverGridDelegateWithMaxCrossAxisExtent(maxCrossAxisExtent: 130, mainAxisExtent: 52, crossAxisSpacing: 6, mainAxisSpacing: 6),
                    itemCount: shown.length,
                    itemBuilder: (_, i) => _tile(shown[i]),
                  ),
      ),
      if (pinned.isEmpty && q.isEmpty && !empty && !pads)
        Padding(
          padding: const EdgeInsets.only(bottom: 4),
          child: Text('Tip: long-press a shortcut to pin it to ★ Pinned.', style: TextStyle(fontSize: 12, color: Theme.of(context).colorScheme.outline)),
        ),
      if (widget.footer != null) widget.footer!,
    ]);
  }
}


/// One big key of the Arrows / Numbers pads; arrows and Backspace repeat while held.
class _PadKey extends StatefulWidget {
  const _PadKey({this.label, this.icon, required this.onTap, this.repeat = false, this.accent = false, this.lit = false, this.small});
  final String? label;
  final IconData? icon;
  final VoidCallback onTap;
  final bool repeat, accent;

  /// Shown lit (like a keyboard's Num Lock light).
  final bool lit;

  /// A small caption under the label / icon.
  final String? small;

  @override
  State<_PadKey> createState() => _PadKeyState();
}

class _PadKeyState extends State<_PadKey> {
  Timer? _hold;
  bool _down = false;

  void _start() {
    setState(() => _down = true);
    widget.onTap();
    if (Store.instance.haptics) HapticFeedback.selectionClick();
    if (widget.repeat) {
      _hold = Timer(const Duration(milliseconds: 400), () => _hold = Timer.periodic(const Duration(milliseconds: 70), (_) => widget.onTap()));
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
    final bg = _down
        ? scheme.primaryContainer
        : widget.lit
            ? scheme.primary
            : (widget.accent ? scheme.secondaryContainer : scheme.surfaceContainerHigh);
    final fg = widget.lit && !_down ? scheme.onPrimary : null;
    Widget main = widget.icon != null
        ? Icon(widget.icon, size: 24, color: fg)
        : Text(widget.label ?? '', style: TextStyle(fontSize: 18, fontWeight: FontWeight.w600, color: fg));
    if (widget.small != null) {
      main = Column(mainAxisSize: MainAxisSize.min, children: [
        main,
        Text(widget.small!, style: TextStyle(fontSize: 11, color: fg ?? scheme.outline)),
      ]);
    }
    return Padding(
      padding: const EdgeInsets.all(3),
      child: Listener(
        onPointerDown: (_) => _start(),
        onPointerUp: (_) => _stop(),
        onPointerCancel: (_) => _stop(),
        child: Container(
          alignment: Alignment.center,
          decoration: BoxDecoration(color: bg, borderRadius: BorderRadius.circular(12)),
          child: main,
        ),
      ),
    );
  }
}

/// Arrow keys laid out like on a keyboard (an upside-down T), with Home / End / PgUp / PgDn.
class _ArrowPad extends StatelessWidget {
  const _ArrowPad({required this.conn});
  final PcConnection conn;

  @override
  Widget build(BuildContext context) {
    Widget k(String key, {String? label, IconData? icon, bool repeat = true}) =>
        Expanded(child: _PadKey(label: label, icon: icon, repeat: repeat, onTap: () => conn.key(key)));
    const gap = Expanded(child: SizedBox());
    return _PadLayout(columns: 3, maxWidth: 320, rows: [
      Row(children: [k('home', label: 'Home', repeat: false), k('up', icon: Icons.keyboard_arrow_up), k('pageup', label: 'PgUp')]),
      Row(children: [k('left', icon: Icons.keyboard_arrow_left), k('down', icon: Icons.keyboard_arrow_down), k('right', icon: Icons.keyboard_arrow_right)]),
      Row(children: [k('end', label: 'End', repeat: false), gap, k('pagedown', label: 'PgDn')]),
    ]);
  }
}

/// Digits laid out like a number pad, with + − * / = and Backspace beside them. Sent as real number-pad keys
/// (Num Lock off = Home / arrows / PgUp…, like a real pad); "=" is the number pad's Enter. An older PC that
/// doesn't know number-pad keys gets the same characters as text. With Num Lock off on the PC (1.0.10+ reports
/// it) the keys show what they do then: Home, arrows, PgUp…; the Num key is lit while Num Lock is on.
class _NumberPad extends StatelessWidget {
  const _NumberPad({required this.conn});
  final PcConnection conn;

  void _send(String numKey, String text) {
    if (conn.numpadKeys) {
      conn.key(numKey);
    } else if (numKey == 'numenter') {
      conn.typeText('=');
    } else if (numKey != 'numlock') {
      conn.typeText(text);
    }
  }

  /// What each digit key does with Num Lock off.
  static const _offLabels = {
    'num7': 'Home', 'num8': '↑', 'num9': 'PgUp', 'num4': '←', 'num5': '', 'num6': '→',
    'num1': 'End', 'num2': '↓', 'num3': 'PgDn', 'num0': 'Ins', 'numdot': 'Del',
  };

  @override
  Widget build(BuildContext context) => ListenableBuilder(listenable: conn, builder: (context, _) => _pad(context));

  Widget _pad(BuildContext context) {
    final off = conn.numpadKeys && conn.numLock == false;
    String show(String numKey, String label) => off ? (_offLabels[numKey] ?? label) : label;
    final moves = {'num8', 'num4', 'num6', 'num2'};
    Widget k(String numKey, String label, {bool accent = false, bool repeat = false}) => Expanded(
        child: _PadKey(
            label: show(numKey, label),
            small: off && _offLabels.containsKey(numKey) && numKey != 'num5' ? label : null,
            accent: accent,
            repeat: repeat || (off && moves.contains(numKey)),
            onTap: () => _send(numKey, label)));
    Widget back() => Expanded(child: _PadKey(icon: Icons.backspace_outlined, accent: true, repeat: true, onTap: () => conn.key('backspace')));
    return _PadLayout(columns: 4, rows: [
            Row(children: [
              if (conn.numpadKeys)
                Expanded(child: _PadKey(label: 'Num', accent: true, lit: conn.numLock == true, onTap: () => _send('numlock', 'Num')))
              else
                const Expanded(child: SizedBox()),
              k('numdiv', '/', accent: true), k('nummul', '*', accent: true), back(),
            ]),
            Row(children: [k('num7', '7'), k('num8', '8'), k('num9', '9'), k('numsub', '−', accent: true)]),
            Row(children: [k('num4', '4'), k('num5', '5'), k('num6', '6'), k('numadd', '+', accent: true)]),
            Row(children: [k('num1', '1'), k('num2', '2'), k('num3', '3'), k('numenter', '=', accent: true)]),
            Row(children: [
              Expanded(flex: 2, child: _PadKey(label: show('num0', '0'), small: off ? '0' : null, onTap: () => _send('num0', '0'))),
              k('numdot', '.'),
              const Expanded(child: SizedBox()),
            ]),
    ]);
  }
}

/// Big media buttons: volume (repeats while held), mute, and the player controls.
class _MediaPad extends StatelessWidget {
  const _MediaPad({required this.conn});
  final PcConnection conn;

  @override
  Widget build(BuildContext context) {
    Widget k(String id, String key, IconData icon, String caption, {bool repeat = false, bool accent = false}) => Expanded(
        child: _PadKey(
            icon: icon,
            small: caption,
            repeat: repeat,
            accent: accent,
            onTap: () {
              conn.key(key);
              Store.instance.noteShortcutUsed(id);
            }));
    return _PadLayout(columns: 3, rows: [
      Row(children: [
        k('voldown', 'volumedown', Icons.volume_down, 'Vol −', repeat: true),
        k('mute', 'mute', Icons.volume_off, 'Mute', accent: true),
        k('volup', 'volumeup', Icons.volume_up, 'Vol +', repeat: true),
      ]),
      Row(children: [
        k('prev', 'prevtrack', Icons.skip_previous, 'Previous'),
        k('play', 'playpause', Icons.play_arrow, 'Play / pause', accent: true),
        k('next', 'nexttrack', Icons.skip_next, 'Next'),
      ]),
    ]);
  }
}

/// Lays out a pad's rows so its keys stay a usable size wherever it is shown: each row as tall as fits
/// (46–68 px), keys never much wider than tall, centred; and when the space is too short for that (the phone
/// held sideways in full screen) the pad scrolls instead of squashing its keys.
class _PadLayout extends StatelessWidget {
  const _PadLayout({required this.rows, required this.columns, this.maxWidth = 360});
  final List<Widget> rows;
  final int columns;
  final double maxWidth;

  static const _minRow = 46.0, _maxRow = 68.0;

  @override
  Widget build(BuildContext context) => LayoutBuilder(builder: (context, box) {
        const pad = EdgeInsets.symmetric(horizontal: 16, vertical: 8);
        final height = box.maxHeight.isFinite ? box.maxHeight - pad.vertical : _maxRow * rows.length;
        final row = (height / rows.length).clamp(_minRow, _maxRow);
        final width = math.max(0.0, math.min(math.min(box.maxWidth - pad.horizontal, maxWidth), row * 1.45 * columns));
        return SingleChildScrollView(
          padding: pad,
          child: ConstrainedBox(
            constraints: BoxConstraints(minHeight: math.max(0.0, height), minWidth: math.max(0.0, box.maxWidth - pad.horizontal)),
            child: Center(
              child: SizedBox(
                width: width,
                child: Column(mainAxisSize: MainAxisSize.min, children: [for (final r in rows) SizedBox(height: row, child: r)]),
              ),
            ),
          ),
        );
      });
}
