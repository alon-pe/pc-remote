import 'dart:async';
import 'dart:math' as math;

import 'package:flutter/material.dart';

import '../connection.dart';
import '../storage.dart';
import '../video.dart';
import 'direct_touch.dart';
import 'floating_menu.dart';
import 'screen_view.dart' show bluetoothPictureStatus, touchpadPanelAction, currentScreenPreset, showPictureQualityPicker;

/// The "Extra screen" tab: turns this phone into another monitor for the PC.
/// The screen stays plugged in on the PC while the toggle is on — also while other tabs are open —
/// and goes away when it's turned off or the app is closed.
class ExtraScreenTab extends StatelessWidget {
  const ExtraScreenTab({super.key, required this.conn, this.fullscreen = false, this.onFullscreen, this.onKeyboard, this.onTurn});
  final PcConnection conn;

  /// Fullscreen: only the phone screen's picture, options in a floating bubble.
  final bool fullscreen;
  final ValueChanged<bool>? onFullscreen;
  final VoidCallback? onKeyboard;

  /// Full screen: turn the phone's picture (and the PC screen) between upright and sideways.
  final VoidCallback? onTurn;

  static (int, int) phonePixels(BuildContext context) {
    final s = View.of(context).physicalSize;
    return (s.width.round(), s.height.round());
  }

  /// The size to give the PC screen: the phone's pixels, turned to the shape chosen with "Turn 90°"
  /// (kept until turned again), or as the phone is held when nothing was chosen.
  static (int, int) extraPixels(BuildContext context) {
    final (w, h) = phonePixels(context);
    final want = Store.instance.extraLandscape;
    if (want == null || want == (w > h)) return (w, h);
    return (h, w);
  }

  /// Whether the PC extra screen is (or will be) sideways.
  static bool extraIsLandscape(BuildContext context, PcConnection conn) {
    final want = Store.instance.extraLandscape;
    if (want != null) return want;
    if (conn.extraWidth > 0 && conn.extraHeight > 0) return conn.extraWidth > conn.extraHeight;
    final (w, h) = phonePixels(context);
    return w > h;
  }

  /// Turns the PC extra screen between upright and sideways and keeps that shape (also on other tabs).
  static void turn(BuildContext context, PcConnection conn) {
    Store.instance.extraLandscape = !extraIsLandscape(context, conn);
    final (w, h) = extraPixels(context);
    conn.refitExtra(w, h);
  }

  @override
  Widget build(BuildContext context) {
    return ListenableBuilder(
      listenable: conn,
      builder: (context, _) {
        final scheme = Theme.of(context).colorScheme;

        if (!conn.extraAllowed) {
          return _Info(
            icon: Icons.desktop_access_disabled,
            title: 'Extra screen not available',
            text: conn.transport.supportsScreen
                ? 'Turn on "Allow phones to be used as an extra screen" in PC Remote on your PC.'
                : 'This PC is running an older PC Remote. Update it on the PC to use the extra screen here.',
          );
        }

        switch (conn.extraState) {
          case ExtraState.on:
            if (fullscreen) {
              return FloatingMenu(
                child: ExtraScreenView(conn: conn),
                menu: (ctx, close) => Column(crossAxisAlignment: CrossAxisAlignment.start, mainAxisSize: MainAxisSize.min, children: [
                  if (onTurn != null) MenuAction(icon: Icons.screen_rotation, label: 'Turn 90°', onTap: () { close(); onTurn!(); }),
                  MenuAction(icon: Icons.swap_horiz, label: 'Move windows', onTap: () { close(); showWindowPicker(context, conn); }),
                  if (onKeyboard != null) MenuAction(icon: Icons.keyboard, label: 'Keyboard', onTap: () { close(); onKeyboard!(); }),
                  touchpadPanelAction(close),
                  if (StreamPicture.wantVideo && !conn.slowLink)
                    MenuAction(icon: Icons.high_quality_outlined, label: 'Quality: $currentVideoQuality', onTap: () {
                      close();
                      showVideoQualityPicker(context);
                    })
                  else
                    MenuAction(icon: Icons.high_quality_outlined, label: 'Quality: ${currentScreenPreset.label}', onTap: () {
                      close();
                      showPictureQualityPicker(context);
                    }),
                  MenuAction(icon: Icons.fullscreen_exit, label: 'Exit full screen', onTap: () { close(); onFullscreen?.call(false); }),
                  MenuAction(icon: Icons.power_settings_new, label: 'Turn off extra screen', onTap: () { close(); onFullscreen?.call(false); _turnOff(context); }),
                ]),
              );
            }
            return Column(children: [
              Expanded(child: ExtraScreenView(conn: conn)),
              Padding(
                padding: const EdgeInsets.fromLTRB(12, 8, 12, 4),
                child: Row(children: [
                  FilledButton.tonalIcon(
                    onPressed: () => showWindowPicker(context, conn),
                    icon: const Icon(Icons.swap_horiz),
                    label: const Text('Move windows'),
                  ),
                  const Spacer(),
                  IconButton(tooltip: 'Turn 90°', icon: const Icon(Icons.screen_rotation), onPressed: () => turn(context, conn)),
                  if (onFullscreen != null)
                    IconButton(tooltip: 'Full screen', icon: const Icon(Icons.fullscreen), onPressed: () => onFullscreen!(true)),
                  if (conn.slowLink) const Padding(padding: EdgeInsets.only(right: 8), child: Tooltip(message: 'Bluetooth is slow: a few frames per second', child: Icon(Icons.bluetooth, size: 18))),
                  const Text('On'),
                  Switch(value: true, onChanged: (_) => _turnOff(context)),
                ]),
              ),
            ]);
          case ExtraState.starting:
          case ExtraState.approve:
            return _Info(
              busy: true,
              title: conn.extraState == ExtraState.approve ? 'Waiting for your PC' : 'Adding a screen to your PC…',
              text: conn.extraMessage ?? 'This takes a few seconds.',
              action: TextButton(onPressed: () => _turnOff(context), child: const Text('Cancel')),
            );
          case ExtraState.off:
          case ExtraState.error:
            return _Info(
              icon: Icons.add_to_queue,
              title: 'Use this phone as an extra screen',
              text: 'Your PC gets another monitor that shows on this phone. Drag windows onto it, '
                  'press Ctrl+Alt+P on the PC, or use "Move windows".\n\n'
                  'It stays on while you use the touchpad or keyboard tabs, and goes away when you turn it off or close the app. '
                  'Its windows then move back to your PC screens.',
              error: conn.extraMessage,
              action: FilledButton.icon(
                onPressed: () {
                  final (w, h) = extraPixels(context);
                  conn.setExtra(true, w, h);
                },
                icon: const Icon(Icons.add_to_queue),
                label: const Text('Turn on extra screen'),
              ),
              color: scheme.primary,
            );
        }
      },
    );
  }

  void _turnOff(BuildContext context) => conn.setExtra(false, 0, 0);
}

/// Picks one of the PC's open windows and moves it onto (or back off) this phone's screen.
Future<void> showWindowPicker(BuildContext context, PcConnection conn) {
  return showModalBottomSheet(
    context: context,
    showDragHandle: true,
    isScrollControlled: true,
    builder: (ctx) => DraggableScrollableSheet(
      expand: false,
      initialChildSize: 0.6,
      maxChildSize: 0.9,
      builder: (ctx, scroll) => FutureBuilder<List<PcWindow>>(
        future: conn.listWindows(),
        builder: (ctx, snap) {
          if (snap.hasError) return Center(child: Text("Couldn't get the PC's windows: ${snap.error}"));
          if (!snap.hasData) return const Center(child: CircularProgressIndicator());
          final wins = snap.data!;
          if (wins.isEmpty) return const Center(child: Text('No windows are open on the PC.'));
          final here = wins.where((w) => w.onThisPhone).toList();
          final there = wins.where((w) => !w.onThisPhone).toList();

          Future<void> move(PcWindow w, {String? toDevice}) async {
            Navigator.pop(ctx);
            final ok = await conn.moveWindow(w.handle, toDevice: toDevice);
            if (!ok && context.mounted) {
              ScaffoldMessenger.of(context).showSnackBar(const SnackBar(
                  content: Text("Windows didn't let that window move (apps running as admin can't be moved).")));
            }
          }

          Widget header(String text) => Padding(
                padding: const EdgeInsets.fromLTRB(20, 12, 20, 4),
                child: Text(text, style: TextStyle(fontWeight: FontWeight.w600, color: Theme.of(ctx).colorScheme.primary)),
              );

          return ListView(controller: scroll, children: [
            if (here.isNotEmpty) ...[
              header('On this phone → send to a PC screen'),
              for (final w in here)
                ListTile(
                  leading: const Icon(Icons.phone_android),
                  title: Text(w.title, maxLines: 1, overflow: TextOverflow.ellipsis),
                  subtitle: Text(w.app),
                  trailing: const Icon(Icons.desktop_windows_outlined),
                  onTap: () async {
                    final dev = await _pickPcScreen(ctx, conn, w.title);
                    if (dev != null) await move(w, toDevice: dev);
                  },
                ),
            ],
            header('On your PC → bring to this phone'),
            if (there.isEmpty)
              const Padding(padding: EdgeInsets.fromLTRB(20, 4, 20, 12), child: Text('Every window is already on this phone.')),
            for (final w in there)
              ListTile(
                leading: const Icon(Icons.web_asset),
                title: Text(w.title, maxLines: 1, overflow: TextOverflow.ellipsis),
                subtitle: Text(w.app),
                trailing: const Icon(Icons.phone_android_outlined),
                onTap: () => move(w),
              ),
          ]);
        },
      ),
    ),
  );
}

/// Asks which of the PC's real screens a window should go to; returns that screen's device name.
Future<String?> _pickPcScreen(BuildContext context, PcConnection conn, String windowTitle) {
  final screens = conn.monitors.where((m) => !m.isPhone && m.device.isNotEmpty).toList();
  if (screens.length == 1) return Future.value(screens.first.device); // only one PC screen: no need to ask
  return showModalBottomSheet<String>(
    context: context,
    showDragHandle: true,
    builder: (ctx) => SafeArea(
      child: Column(mainAxisSize: MainAxisSize.min, crossAxisAlignment: CrossAxisAlignment.start, children: [
        Padding(
          padding: const EdgeInsets.fromLTRB(20, 0, 20, 8),
          child: Text('Move "$windowTitle" to…', maxLines: 2, overflow: TextOverflow.ellipsis,
              style: const TextStyle(fontWeight: FontWeight.w600)),
        ),
        for (final m in screens)
          ListTile(
            leading: Icon(m.primary ? Icons.desktop_windows : Icons.monitor),
            title: Text('Screen ${m.index + 1}${m.primary ? ' · main' : ''}'),
            subtitle: Text('${m.width}×${m.height}'),
            onTap: () => Navigator.pop(ctx, m.device),
          ),
        if (screens.isEmpty) const ListTile(title: Text('No PC screens found.')),
      ]),
    ),
  );
}

/// Shows the phone's own PC screen and turns touches into mouse input on it:
/// tap = click, long-press = right-click, drag = drag (hold left button), two fingers = scroll.
class ExtraScreenView extends StatefulWidget {
  const ExtraScreenView({super.key, required this.conn});
  final PcConnection conn;

  @override
  State<ExtraScreenView> createState() => _ExtraScreenViewState();
}

class _ExtraScreenViewState extends State<ExtraScreenView> {
  StreamSubscription? _frameSub, _msgSub;
  late final _pic = StreamPicture(widget.conn); // video or pictures
  double _aspect = 16 / 9;
  String? _error;

  late final _touch = DirectTouch(widget.conn);
  int _owner = 0;
  late final Timer _tick = Timer.periodic(const Duration(seconds: 1), (_) {
    if (!mounted) return;
    if (!_pic.hasPicture) setState(() {});
    _matchShape();
  });
  DateTime _lastRefit = DateTime.fromMillisecondsSinceEpoch(0);

  /// The PC screen doesn't have the wanted shape (the phone was turned, e.g. in full screen where the
  /// orientation change can go unnoticed, or "Turn 90°" chose one): ask the PC to switch it. At most every 3 seconds.
  void _matchShape() {
    if (_c.extraState != ExtraState.on || _c.extraWidth <= 0 || _c.extraHeight <= 0) return;
    final (pw, ph) = ExtraScreenTab.extraPixels(context);
    if ((_c.extraWidth > _c.extraHeight) == (pw > ph)) return;
    final now = DateTime.now();
    if (now.difference(_lastRefit) < const Duration(seconds: 3)) return;
    _lastRefit = now;
    _c.refitExtra(pw, ph);
  }
  Orientation? _orientation;

  PcConnection get _c => widget.conn;

  @override
  void initState() {
    super.initState();
    if (_c.extraWidth > 0 && _c.extraHeight > 0) _aspect = _c.extraWidth / _c.extraHeight;
    _tick; // start the waiting-status refresh
    _pic.addListener(() {
      if (mounted) setState(() {});
    });
    _frameSub = _c.frames.listen(_pic.add);
    _msgSub = _c.messages.where((m) => m['t'] == 'scr').listen((m) {
      if (!mounted) return;
      setState(() {
        if (m['on'] == true) {
          final w = (m['w'] as num).toDouble(), h = (m['h'] as num).toDouble();
          if (w > 0 && h > 0) _aspect = w / h;
          _error = null;
        } else {
          _error = m['reason'] as String?;
        }
      });
    });
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (!mounted) return;
      final (pw, ph) = ExtraScreenTab.extraPixels(context);
      // Match the PC screen's shape to the chosen one / how the phone is held right now.
      if (_c.extraWidth > 0 && _c.extraHeight > 0 && (_c.extraWidth > _c.extraHeight) != (pw > ph)) _c.refitExtra(pw, ph);
      _startStream();
    });
    Store.instance.addListener(_onSettings);
  }

  (int, int)? _videoUsed;
  int? _presetUsed;

  /// Video (Wi-Fi): the shared 1080p/720p × 60/30 fps choice. Pictures (Bluetooth): the same quality as the
  /// Screen tab (Data saver / Balanced / Sharp / Smooth). Never more than the phone's own size.
  void _startStream() {
    final (pw, ph) = ExtraScreenTab.phonePixels(context);
    final s = Store.instance;
    final p = currentScreenPreset;
    final video = StreamPicture.wantVideo && !_c.slowLink;
    _videoUsed = (s.videoLines, s.videoFps);
    _presetUsed = s.screenQuality;
    _owner = _c.startScreen(
      extra: true,
      maxWidth: math.min(math.max(pw, ph), video ? (s.videoLines == 720 ? 1280 : 1920) : p.width),
      quality: p.quality,
      fps: p.fps,
      video: StreamPicture.wantVideo,
      videoFps: s.videoFps,
    );
  }

  /// The quality was changed (a full-screen menu, the Screen tab or Settings): restart with it.
  void _onSettings() {
    if (!mounted || _videoUsed == null) return;
    final s = Store.instance;
    final changed = StreamPicture.wantVideo && !_c.slowLink
        ? (s.videoLines, s.videoFps) != _videoUsed
        : s.screenQuality != _presetUsed;
    if (changed) _startStream();
  }

  @override
  void dispose() {
    Store.instance.removeListener(_onSettings);
    _frameSub?.cancel();
    _pic.dispose();
    _msgSub?.cancel();
    _touch.dispose();
    _tick.cancel();
    Store.instance.removeListener(_onSettings);
    if (_c.connected) _c.stopScreen(_owner); // only the picture stops; the extra screen stays on the PC
    super.dispose();
  }

  /// Phone turned sideways (or back): reshape the PC screen to match.
  void _checkOrientation(BuildContext context) {
    final o = MediaQuery.orientationOf(context);
    if (_orientation != null && _orientation != o) {
      WidgetsBinding.instance.addPostFrameCallback((_) {
        if (!mounted) return;
        final (w, h) = ExtraScreenTab.extraPixels(context);
        if (_c.extraWidth > 0 && _c.extraHeight > 0 && (_c.extraWidth > _c.extraHeight) == (w > h)) return;
        _c.refitExtra(w, h);
      });
    }
    _orientation = o;
  }

  @override
  Widget build(BuildContext context) {
    _checkOrientation(context);
    return Container(
      color: Colors.black,
      child: LayoutBuilder(builder: (context, box) {
        var w = box.maxWidth, h = w / _aspect;
        if (h > box.maxHeight) {
          h = box.maxHeight;
          w = h * _aspect;
        }
        _touch.size = Size(w, h);
        return Stack(alignment: Alignment.center, children: [
          SizedBox(
            width: w,
            height: h,
            child: Listener(
              behavior: HitTestBehavior.opaque,
              onPointerDown: _touch.down,
              onPointerMove: _touch.move,
              onPointerUp: (e) => _touch.up(e),
              onPointerCancel: (e) => _touch.up(e, cancelled: true),
              child: Stack(children: [
                Positioned.fill(child: _picture()),
                if (_c.slowLink) Positioned.fill(child: TouchMarker(touch: _touch)),
              ]),
            ),
          ),
          if (_error != null) _errorBox(),
        ]);
      }),
    );
  }

  Widget _errorBox() => Positioned(
        bottom: 16,
        child: Container(
          padding: const EdgeInsets.all(10),
          decoration: BoxDecoration(color: Colors.black87, borderRadius: BorderRadius.circular(8)),
          child: Text(_error!, style: const TextStyle(color: Colors.white)),
        ),
      );

  Widget _picture() => !_pic.hasPicture
                  ? Center(
                      child: Column(mainAxisSize: MainAxisSize.min, children: [
                        const CircularProgressIndicator(),
                        if (bluetoothPictureStatus(_c) case final status?)
                          Padding(
                            padding: const EdgeInsets.all(16),
                            child: Text(status, textAlign: TextAlign.center, style: const TextStyle(color: Colors.white70, fontSize: 12)),
                          ),
                      ]),
                    )
                  : _pic.build();
}

class _Info extends StatelessWidget {
  const _Info({this.icon, required this.title, required this.text, this.error, this.action, this.busy = false, this.color});
  final IconData? icon;
  final String title, text;
  final String? error;
  final Widget? action;
  final bool busy;
  final Color? color;

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    return Center(
      child: SingleChildScrollView(
        padding: const EdgeInsets.all(28),
        child: Column(mainAxisSize: MainAxisSize.min, children: [
          if (busy) const CircularProgressIndicator() else Icon(icon, size: 56, color: color ?? scheme.outline),
          const SizedBox(height: 20),
          Text(title, textAlign: TextAlign.center, style: Theme.of(context).textTheme.titleLarge),
          const SizedBox(height: 10),
          Text(text, textAlign: TextAlign.center, style: TextStyle(color: scheme.outline)),
          if (error != null) ...[
            const SizedBox(height: 14),
            Text(error!, textAlign: TextAlign.center, style: TextStyle(color: scheme.error)),
          ],
          if (action != null) ...[const SizedBox(height: 24), action!],
        ]),
      ),
    );
  }
}
