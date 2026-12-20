import 'dart:async';

import 'package:flutter/material.dart';

import '../connection.dart';
import '../models.dart';
import '../storage.dart';
import '../video.dart';
import '../transport.dart';
import 'direct_touch.dart';
import 'floating_menu.dart';
import 'keyboard_dock.dart' show ScreenKeyboard;

/// Live view of a PC monitor that you can also control.
///   Control mode: tap = click, long-press = right-click, drag = drag, two fingers = scroll.
///   Zoom mode: pinch to zoom and drag to look around (view only, nothing is clicked). Zoom in, then switch
///   back to Control to work on small things precisely.
class ScreenView extends StatefulWidget {
  const ScreenView({super.key, required this.conn, this.fullscreen = false, this.onFullscreen, this.onKeyboard});
  final PcConnection conn;

  /// Fullscreen: only the picture, with the controls in a floating bubble (see RemoteScreen).
  final bool fullscreen;
  final ValueChanged<bool>? onFullscreen;
  final VoidCallback? onKeyboard;

  @override
  State<ScreenView> createState() => _ScreenViewState();
}

class _ScreenViewState extends State<ScreenView> {
  static const _presets = screenPresets;

  final _transform = TransformationController();
  StreamSubscription? _frameSub, _msgSub;
  late final _pic = StreamPicture(widget.conn); // video or pictures
  double _aspect = 16 / 9;
  late int _monitor = widget.conn.shownMonitor; // the one the other view (normal / full screen) showed
  bool _zoomMode = false;
  int _owner = 0; // which picture stream is ours (see PcConnection.startScreen)
  late final _touch = DirectTouch(widget.conn);
  String? _error;
  int _fps = 0;
  Timer? _fpsTimer;

  PcConnection get _c => widget.conn;

  @override
  void initState() {
    super.initState();
    if (!_c.screenAllowed) return;
    _pic.addListener(() {
      if (mounted) setState(() {});
    });
    _frameSub = _c.frames.listen(_pic.add);
    Store.instance.addListener(_onSettings);
    _msgSub = _c.messages.listen((m) {
      if (m['t'] != 'scr' || !mounted) return;
      setState(() {
        if (m['on'] == true) {
          final w = (m['w'] as num).toDouble(), h = (m['h'] as num).toDouble();
          if (w > 0 && h > 0) _aspect = w / h;
          _monitor = m['mon'] as int? ?? _monitor;
          if (m['xs'] != true) _c.shownMonitor = _monitor; // not the phone's own extra-screen stream
          _error = null;
        } else {
          _error = m['reason'] as String? ?? 'Screen view stopped';
        }
      });
    });
    _fpsTimer = Timer.periodic(const Duration(seconds: 1), (_) {
      if (mounted) setState(() => _fps = _pic.framesThisSecond);
      _pic.framesThisSecond = 0;
    });
    _start();
  }

  // Before the PC confirms which monitor it's streaming, -1 means "the main one".
  bool _isShown(MonitorInfo m) => _monitor == m.index || (_monitor == -1 && m.primary);

  void _switchTo(int index) {
    if (index == _monitor) return;
    setState(() => _monitor = index);
    _c.shownMonitor = index;
    _transform.value = Matrix4.identity();
    _start();
  }

  /// Showing H.264 video (Wi-Fi, phone supports it) rather than pictures.
  bool get _isVideo => StreamPicture.wantVideo && !_c.slowLink;

  void _start() {
    final p = _presets[Store.instance.screenQuality.clamp(0, _presets.length - 1)];
    if (_presetUsed == null) Store.instance.addListener(_onPresetSetting);
    _presetUsed = Store.instance.screenQuality;
    // Monitor indexes shift when screens are added/removed (e.g. a phone extra screen); device names don't.
    final device = _c.monitors.where((m) => m.index == _monitor).firstOrNull?.device;
    final video = StreamPicture.wantVideo;
    _videoUsed = (Store.instance.videoLines, Store.instance.videoFps);
    _owner = _c.startScreen(
      monitor: _monitor,
      device: (device?.isEmpty ?? true) ? null : device,
      // Video: 720p or 1080p and 30 or 60 frames a second (quality menu); pictures: the preset.
      maxWidth: video ? (Store.instance.videoLines == 720 ? 1280 : 1920) : p.width,
      quality: p.quality,
      fps: p.fps,
      video: video,
      videoFps: Store.instance.videoFps,
    );
  }

  (int, int)? _videoUsed;

  /// The video quality was changed (here, in the other view, or in Settings): restart the stream with it.
  void _onSettings() {
    final now = (Store.instance.videoLines, Store.instance.videoFps);
    if (_videoUsed != null && now != _videoUsed && _isVideo && mounted) _start();
  }

  int? _presetUsed;

  void _onPresetSetting() {
    if (mounted && _presetUsed != null && Store.instance.screenQuality != _presetUsed) _start();
  }

  @override
  void dispose() {
    Store.instance.removeListener(_onSettings);
    Store.instance.removeListener(_onPresetSetting);
    _frameSub?.cancel();
    _pic.dispose();
    _msgSub?.cancel();
    _fpsTimer?.cancel();
    _transform.dispose();
    _touch.dispose();
    if (_c.screenAllowed && _c.connected) _c.stopScreen(_owner);
    super.dispose();
  }


  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;

    if (!_c.screenAllowed) {
      return _Message(
        icon: Icons.desktop_access_disabled,
        text: _c.transport.supportsScreen
            ? 'Screen viewing is turned off on this PC. Turn on "Allow phones to view this screen" in PC Remote.'
            : 'This PC is running an older PC Remote that only shows the screen over Wi-Fi. Update it on the PC.',
      );
    }

    final picture = _picture();
    if (widget.fullscreen) {
      return FloatingMenu(
        child: Stack(children: [
          Positioned.fill(child: picture),
          if (_error != null)
            Positioned(left: 12, right: 12, bottom: 12, child: Text(_error!, textAlign: TextAlign.center, style: TextStyle(color: scheme.error))),
        ]),
        menu: (context, close) => Column(crossAxisAlignment: CrossAxisAlignment.start, mainAxisSize: MainAxisSize.min, children: [
          _modeSwitch(),
          if (_c.monitors.length > 1) ...[const SizedBox(height: 10), _monitorChips(Theme.of(context).colorScheme)],
          const SizedBox(height: 6),
          if (_isVideo)
            MenuAction(icon: Icons.high_quality_outlined, label: 'Quality: $currentVideoQuality', onTap: () {
              close();
              showVideoQualityPicker(context);
            })
          else
            _qualityMenu(dark: true),
          if (_zoomMode) MenuAction(icon: Icons.zoom_out_map, label: 'Reset zoom', onTap: _resetZoom),
          if (widget.onKeyboard != null) MenuAction(icon: Icons.keyboard, label: 'Keyboard', onTap: () { close(); widget.onKeyboard!(); }),
          touchpadPanelAction(close),
          MenuAction(icon: Icons.fullscreen_exit, label: 'Exit full screen', onTap: () { close(); widget.onFullscreen?.call(false); }),
          Padding(padding: const EdgeInsets.only(top: 6, left: 6), child: Text('$_fps fps', style: const TextStyle(color: Colors.white54, fontSize: 12))),
        ]),
      );
    }

    return Column(children: [
      Expanded(child: picture),
      if (_error != null)
        Padding(padding: const EdgeInsets.all(8), child: Text(_error!, style: TextStyle(color: scheme.error))),
      if (_c.slowLink)
        Padding(
          padding: const EdgeInsets.fromLTRB(12, 8, 12, 0),
          child: Text('Bluetooth is slow: the picture is low quality and updates a few times a second. Use Wi-Fi for a smooth view.',
              style: TextStyle(color: scheme.outline, fontSize: 12)),
        ),
      // One button per PC monitor; tapping switches the live view (and where taps click) to that screen.
      if (_c.monitors.length > 1)
        SingleChildScrollView(
          scrollDirection: Axis.horizontal,
          padding: const EdgeInsets.fromLTRB(8, 8, 8, 0),
          child: _monitorChips(scheme),
        ),
      Padding(
        padding: const EdgeInsets.fromLTRB(8, 8, 8, 0),
        child: Row(children: [
          _modeSwitch(),
          const SizedBox(width: 4),
          _qualityMenu(),
          if (_zoomMode) IconButton(tooltip: 'Reset zoom', icon: const Icon(Icons.zoom_out_map), onPressed: _resetZoom),
          const Spacer(),
          Text('$_fps fps', style: TextStyle(color: scheme.outline, fontSize: 12)),
          if (widget.onFullscreen != null)
            IconButton(tooltip: 'Full screen', icon: const Icon(Icons.fullscreen), onPressed: () => widget.onFullscreen!(true)),
        ]),
      ),
    ]);
  }

  void _resetZoom() => _transform.value = Matrix4.identity();

  Widget _modeSwitch() => SegmentedButton<bool>(
        showSelectedIcon: false,
        style: const ButtonStyle(visualDensity: VisualDensity.compact),
        segments: const [
          ButtonSegment(value: false, icon: Icon(Icons.mouse_outlined, size: 18), label: Text('Control')),
          ButtonSegment(value: true, icon: Icon(Icons.zoom_in, size: 18), label: Text('Zoom')),
        ],
        selected: {_zoomMode},
        onSelectionChanged: (v) => setState(() => _zoomMode = v.first),
      );

  Widget _monitorChips(ColorScheme scheme) => Wrap(spacing: 8, runSpacing: 6, children: [
        for (final m in _c.monitors)
          ChoiceChip(
            avatar: Icon(Icons.monitor, size: 18, color: _isShown(m) ? scheme.onSecondaryContainer : scheme.outline),
            label: Text(m.isPhone ? 'Phone screen' : 'Screen ${m.index + 1}${m.primary ? ' · main' : ''}'),
            tooltip: '${m.width}×${m.height}',
            selected: _isShown(m),
            onSelected: (_) => _switchTo(m.index),
          ),
      ]);

  /// Pictures (Bluetooth, or video off): the presets. Video: 720p / 1080p and 30 / 60 fps.
  Widget _qualityMenu({bool dark = false}) => PopupMenuButton<int>(
        tooltip: 'Quality',
        initialValue: _isVideo ? null : Store.instance.screenQuality,
        onSelected: (i) {
          if (_isVideo) {
            final (lines, fps) = videoQualities[i];
            Store.instance.videoLines = lines;
            Store.instance.videoFps = fps; // the listener restarts the stream
            return;
          }
          Store.instance.screenQuality = i;
          _start();
        },
        itemBuilder: (_) => _isVideo
            ? [
                for (var i = 0; i < videoQualities.length; i++)
                  CheckedPopupMenuItem(
                    value: i,
                    checked: Store.instance.videoLines == videoQualities[i].$1 && Store.instance.videoFps == videoQualities[i].$2,
                    child: Text(videoQualityLabel(videoQualities[i].$1, videoQualities[i].$2)),
                  ),
              ]
            : [
                for (var i = 0; i < _presets.length; i++) PopupMenuItem(value: i, child: Text(_presets[i].label)),
              ],
        child: Padding(
          padding: const EdgeInsets.all(8),
          child: dark
              ? Row(mainAxisSize: MainAxisSize.min, children: [
                  const Icon(Icons.high_quality_outlined, color: Colors.white, size: 20),
                  const SizedBox(width: 12),
                  Text(_isVideo
                      ? 'Quality: $currentVideoQuality'
                      : 'Quality: ${_presets[Store.instance.screenQuality.clamp(0, _presets.length - 1)].label}',
                      style: const TextStyle(color: Colors.white)),
                ])
              : const Icon(Icons.high_quality_outlined),
        ),
      );

  /// The PC picture with touch control / zoom.
  Widget _picture() => Container(
        color: Colors.black,
        child: LayoutBuilder(builder: (context, box) {
          // Fit the PC screen into the available space.
          var w = box.maxWidth, h = w / _aspect;
          if (h > box.maxHeight) {
            h = box.maxHeight;
            w = h * _aspect;
          }
          final size = Size(w, h);
          _touch.size = size;
          final status = bluetoothPictureStatus(_c);
          final picture = !_pic.hasPicture
              ? Center(
                  child: Column(mainAxisSize: MainAxisSize.min, children: [
                    const CircularProgressIndicator(),
                    if (status != null)
                      Padding(
                        padding: const EdgeInsets.all(16),
                        child: Text(status, textAlign: TextAlign.center, style: const TextStyle(color: Colors.white70, fontSize: 12)),
                      ),
                  ]),
                )
              : _pic.build();
          return InteractiveViewer(
            transformationController: _transform,
            minScale: 1,
            maxScale: 6,
            panEnabled: _zoomMode,
            scaleEnabled: _zoomMode,
            child: Center(
              child: SizedBox.fromSize(
                size: size,
                // Touch positions here are in picture coordinates even when zoomed in.
                // Zoom mode only looks (pinch / pan); nothing is clicked on the PC.
                child: _zoomMode
                    ? picture
                    : Listener(
                        behavior: HitTestBehavior.opaque,
                        onPointerDown: _touch.down,
                        onPointerMove: _touch.move,
                        onPointerUp: (e) => _touch.up(e),
                        onPointerCancel: (e) => _touch.up(e, cancelled: true),
                        child: _c.slowLink
                            ? Stack(children: [Positioned.fill(child: picture), Positioned.fill(child: TouchMarker(touch: _touch))])
                            : picture,
                      ),
              ),
            ),
          );
        }),
      );
}

class _Message extends StatelessWidget {
  const _Message({required this.icon, required this.text});
  final IconData icon;
  final String text;

  @override
  Widget build(BuildContext context) {
    final muted = Theme.of(context).colorScheme.outline;
    return Center(
      child: Padding(
        padding: const EdgeInsets.all(32),
        child: Column(mainAxisSize: MainAxisSize.min, children: [
          Icon(icon, size: 56, color: muted),
          const SizedBox(height: 16),
          Text(text, textAlign: TextAlign.center, style: TextStyle(color: muted)),
        ]),
      ),
    );
  }
}

/// While waiting for the first picture over Bluetooth, shows how much picture data has arrived — so
/// "nothing at all" and "arriving slowly" can be told apart.
String? bluetoothPictureStatus(PcConnection c) {
  final t = c.transport;
  if (t is! BleTransport) return null;
  final kb = (t.frameBytesReceived / 1024).toStringAsFixed(1);
  return t.frameBytesReceived == 0
      ? 'Waiting for the picture over Bluetooth… nothing received yet.'
      : 'Receiving the picture over Bluetooth… $kb KB so far, ${t.framesReceived} complete.';
}


/// Full-screen menu item that shows or hides the touchpad panel next to the picture.
Widget touchpadPanelAction(VoidCallback close) {
  final shown = !ScreenKeyboard.panelHidden.value;
  return MenuAction(
    icon: shown ? Icons.view_sidebar_outlined : Icons.view_sidebar,
    label: shown ? 'Hide touchpad' : 'Show touchpad',
    onTap: () {
      close();
      ScreenKeyboard.panelHidden.value = shown;
    },
  );
}


/// Picture qualities (pictures = Bluetooth, or a PC without video). Shared by Screen and Extra screen.
const screenPresets = [
  (label: 'Data saver', width: 960, quality: 40, fps: 8),
  (label: 'Balanced', width: 1280, quality: 60, fps: 15),
  (label: 'Sharp', width: 1920, quality: 75, fps: 20),
  (label: 'Smooth', width: 1280, quality: 45, fps: 30), // softer, but up to 30 pictures a second
];

({String label, int width, int quality, int fps}) get currentScreenPreset =>
    screenPresets[Store.instance.screenQuality.clamp(0, screenPresets.length - 1)];

/// A small centred dialog (easy to see in full screen); the views listening to the setting restart their stream.
Future<void> showPictureQualityPicker(BuildContext context) => showDialog(
      context: context,
      builder: (ctx) => SimpleDialog(
        title: const Text('Quality'),
        children: [
          for (var i = 0; i < screenPresets.length; i++)
            ListTile(
              leading: Icon(Store.instance.screenQuality == i ? Icons.radio_button_checked : Icons.radio_button_off),
              title: Text(screenPresets[i].label),
              subtitle: Text('${screenPresets[i].width} wide · up to ${screenPresets[i].fps} a second'),
              onTap: () {
                Store.instance.screenQuality = i;
                Navigator.pop(ctx);
              },
            ),
        ],
      ),
    );
