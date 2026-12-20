import 'dart:async';
import 'dart:io';
import 'dart:ui' as ui;

import 'package:flutter/foundation.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import 'connection.dart';
import 'storage.dart';
import 'widgets/frame_compositor.dart';

/// The phone's hardware H.264 decoder (Android MediaCodec), drawing into a Flutter texture.
/// See android/.../VideoDecoders.kt.
class VideoDecoder {
  static const _ch = MethodChannel('pcremote/video');
  static bool _supported = false;

  /// Whether this phone can show H.264 video. Call [init] once at startup.
  static bool get supported => _supported;

  static Future<void> init() async {
    if (kIsWeb || !Platform.isAndroid) return;
    try {
      _supported = await _ch.invokeMethod<bool>('supported') ?? false;
    } catch (_) {
      _supported = false;
    }
  }

  int? textureId;
  bool _released = false;
  Future<int?>? _creating;

  Future<int?> _ensure() => _creating ??= () async {
        final id = await _ch.invokeMethod<int>('create');
        if (_released && id != null) {
          await _ch.invokeMethod('release', {'id': id});
          return null;
        }
        return textureId = id;
      }();

  /// Decodes one access unit; false = the decoder needs a keyframe (ask the PC with "kf").
  Future<bool> feed(Uint8List au, int width, int height, bool key) async {
    final id = await _ensure();
    if (id == null) return true;
    try {
      return await _ch.invokeMethod<bool>('feed', {'id': id, 'data': au, 'w': width, 'h': height, 'key': key}) ?? false;
    } catch (_) {
      return false;
    }
  }

  void release() {
    _released = true;
    final id = textureId;
    textureId = null;
    if (id != null) _ch.invokeMethod('release', {'id': id});
  }
}

/// The PC picture of one screen view, whichever way it arrives:
///   - H.264 video (Wi-Fi, when the phone supports it): 'V' ‖ flags ‖ w u16 ‖ h u16 ‖ Annex-B access unit;
///   - JPEG pictures / changed tiles (Bluetooth, older PCs): see [FrameCompositor].
/// Confirms each packet to the PC ("ack") so a slow link drops frames instead of lagging.
class StreamPicture extends ChangeNotifier {
  StreamPicture(this.conn);
  final PcConnection conn;

  final _compositor = FrameCompositor();
  VideoDecoder? _video;
  ui.Image? image;

  /// Size of the video, once the first video frame is on screen.
  Size? videoSize;
  int framesThisSecond = 0;
  DateTime _lastKfAsk = DateTime.fromMillisecondsSinceEpoch(0);
  bool _disposed = false;

  bool get hasPicture => image != null || (videoSize != null && _video?.textureId != null);

  /// What to ask the PC for when starting a stream.
  static bool get wantVideo => VideoDecoder.supported && Store.instance.videoStream;

  Future<void> add(Uint8List data) async {
    if (_disposed) return;
    if (data.length > 6 && data[0] == 0x56) return _addVideo(data);
    final changed = await _compositor.add(data); // whole picture, or just the changed areas (Bluetooth)
    if (_disposed) return;
    if (changed) {
      image = _compositor.image;
      if (videoSize != null) videoSize = null; // switched back to pictures
      framesThisSecond++;
      notifyListeners();
    }
    // Ask for the next frame only once this one is on screen, so slow links never build up lag.
    WidgetsBinding.instance.addPostFrameCallback((_) => conn.ackFrame());
  }

  Future<void> _addVideo(Uint8List data) async {
    final bd = ByteData.sublistView(data);
    final key = (data[1] & 1) == 1;
    final w = bd.getUint16(2), h = bd.getUint16(4);
    final v = _video ??= VideoDecoder();
    final ok = await v.feed(Uint8List.sublistView(data, 6), w, h, key);
    if (_disposed) return;
    conn.ackFrame();
    if (!ok) {
      // Lost the thread (joined mid-stream, a decoder hiccup): ask for a full picture, at most twice a second.
      final now = DateTime.now();
      if (now.difference(_lastKfAsk) > const Duration(milliseconds: 500)) {
        _lastKfAsk = now;
        conn.requestKeyframe();
      }
      return;
    }
    framesThisSecond++;
    final size = Size(w.toDouble(), h.toDouble());
    if (videoSize != size || image != null) {
      videoSize = size;
      image = null;
      notifyListeners();
    }
  }

  /// The picture, stretched to fill its box (the caller sizes the box to the PC screen's shape).
  Widget build() {
    final id = _video?.textureId;
    if (videoSize != null && id != null) return Texture(textureId: id, filterQuality: FilterQuality.medium);
    return RawImage(image: image, fit: BoxFit.fill, filterQuality: FilterQuality.medium);
  }

  @override
  void dispose() {
    _disposed = true;
    _video?.release();
    _compositor.dispose();
    super.dispose();
  }
}


/// The video quality choices (Screen and Extra screen share them): lines × frames a second.
const videoQualities = [(1080, 60), (1080, 30), (720, 60), (720, 30)];

String videoQualityLabel(int lines, int fps) => '${lines}p · $fps fps';

String get currentVideoQuality => videoQualityLabel(Store.instance.videoLines, Store.instance.videoFps);

/// A small centred dialog (easy to see in full screen) with the four choices; picking one applies it right
/// away: the Screen / Extra screen view listening to the setting restarts its stream.
Future<void> showVideoQualityPicker(BuildContext context) => showDialog(
      context: context,
      builder: (ctx) => SimpleDialog(
        title: const Text('Video quality'),
        children: [
          for (final (lines, fps) in videoQualities)
            ListTile(
              leading: Icon(
                Store.instance.videoLines == lines && Store.instance.videoFps == fps ? Icons.radio_button_checked : Icons.radio_button_off,
              ),
              title: Text(videoQualityLabel(lines, fps)),
              subtitle: Text(switch ((lines, fps)) {
                (1080, 60) => 'Sharpest and smoothest; needs good Wi-Fi',
                (1080, 30) => 'Sharp (default)',
                (720, 60) => 'Smooth, lighter on Wi-Fi',
                _ => 'Lightest',
              }),
              onTap: () {
                Store.instance.videoLines = lines;
                Store.instance.videoFps = fps;
                Navigator.pop(ctx);
              },
            ),
        ],
      ),
    );
