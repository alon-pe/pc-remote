import 'dart:async';
import 'dart:typed_data';
import 'dart:ui' as ui;

/// Builds the PC picture from what the PC sends:
///   - a whole JPEG (starts with FF D8), or
///   - only the changed areas (Bluetooth): 'T' ‖ count (u16 BE) ‖ for each: x, y, w, h (u16 BE) ‖
///     JPEG length (u32 BE) ‖ JPEG — painted on top of the last picture.
class FrameCompositor {
  ui.Image? image;
  ui.Image? _retired; // the previous picture may still be on screen until the next rebuild
  Future<void> _queue = Future.value();

  /// Adds one update; completes with true when [image] changed. Updates are applied in arrival order.
  Future<bool> add(Uint8List data) {
    final done = _queue.then((_) => _apply(data)).catchError((_) => false);
    _queue = done;
    return done;
  }

  Future<bool> _apply(Uint8List data) async {
    if (data.length > 2 && data[0] == 0xFF && data[1] == 0xD8) {
      _replace(await _decode(data));
      return true;
    }
    final base = image;
    if (data.isEmpty || data[0] != 0x54 || base == null) return false; // pieces need a whole picture first

    final bd = ByteData.sublistView(data);
    final count = bd.getUint16(1);
    var o = 3;
    final recorder = ui.PictureRecorder();
    final canvas = ui.Canvas(recorder);
    canvas.drawImage(base, ui.Offset.zero, ui.Paint());
    final tiles = <ui.Image>[];
    try {
      for (var i = 0; i < count; i++) {
        final x = bd.getUint16(o), y = bd.getUint16(o + 2), w = bd.getUint16(o + 4), h = bd.getUint16(o + 6);
        final len = bd.getUint32(o + 8);
        o += 12;
        final tile = await _decode(Uint8List.sublistView(data, o, o + len));
        o += len;
        tiles.add(tile);
        canvas.drawImageRect(
          tile,
          ui.Rect.fromLTWH(0, 0, tile.width.toDouble(), tile.height.toDouble()),
          ui.Rect.fromLTWH(x.toDouble(), y.toDouble(), w.toDouble(), h.toDouble()),
          ui.Paint(),
        );
      }
      final picture = recorder.endRecording();
      final next = await picture.toImage(base.width, base.height);
      picture.dispose();
      _replace(next);
      return true;
    } finally {
      for (final t in tiles) {
        t.dispose();
      }
    }
  }

  void _replace(ui.Image next) {
    _retired?.dispose();
    _retired = image;
    image = next;
  }

  static Future<ui.Image> _decode(Uint8List bytes) async {
    final codec = await ui.instantiateImageCodec(bytes);
    final frame = await codec.getNextFrame();
    codec.dispose();
    return frame.image;
  }

  void dispose() {
    _retired?.dispose();
    image?.dispose();
    _retired = image = null;
  }
}
