import 'dart:io';
import 'dart:typed_data';
import 'dart:ui' as ui;

import 'package:flutter_test/flutter_test.dart';
import 'package:pc_remote/widgets/frame_compositor.dart';

/// Fixtures made by the PC's own code (TileDiff + EncodeJpeg): a red 256×128 picture, then an update that
/// only carries a blue square painted at (128,0)–(192,64).
void main() {
  Future<(int, int, int)> pixel(ui.Image img, int x, int y) async {
    final bytes = (await img.toByteData(format: ui.ImageByteFormat.rawRgba))!;
    final i = (y * img.width + x) * 4;
    return (bytes.getUint8(i), bytes.getUint8(i + 1), bytes.getUint8(i + 2));
  }

  bool isRed((int, int, int) p) => p.$1 > 200 && p.$2 < 60 && p.$3 < 60;
  bool isBlue((int, int, int) p) => p.$3 > 200 && p.$1 < 60 && p.$2 < 60;

  testWidgets('a changed-area update is painted onto the last whole picture', (tester) async {
    await tester.runAsync(() async {
      final full = Uint8List.fromList(File('test/fixtures/full.jpg').readAsBytesSync());
      final update = Uint8List.fromList(File('test/fixtures/update.bin').readAsBytesSync());
      final c = FrameCompositor();

      expect(await c.add(update), isFalse, reason: 'pieces are ignored until a whole picture arrived');
      expect(await c.add(full), isTrue);
      expect(isRed(await pixel(c.image!, 160, 32)), isTrue);

      expect(await c.add(update), isTrue);
      final img = c.image!;
      expect((img.width, img.height), (256, 128));
      expect(isBlue(await pixel(img, 160, 32)), isTrue, reason: 'changed area now blue');
      expect(isRed(await pixel(img, 40, 32)), isTrue, reason: 'unchanged area still red');
      expect(isRed(await pixel(img, 160, 100)), isTrue, reason: 'below the change still red');
      c.dispose();
    });
  });
}
