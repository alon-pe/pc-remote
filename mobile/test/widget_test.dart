import 'package:flutter_test/flutter_test.dart';
import 'dart:typed_data';

import 'package:pc_remote/models.dart';
import 'package:pc_remote/transport.dart';

void main() {
  test('parses the Wi-Fi connect QR code', () {
    const raw = 'pcremote://connect?n=My%20PC&id=abc123&tk=tok&via=wifi&h=10.0.0.5,192.168.1.2&p=47800';
    final pc = PcEntry.fromQr(raw)!;
    expect(pc.name, 'My PC');
    expect(pc.id, 'abc123');
    expect(pc.hosts, ['10.0.0.5', '192.168.1.2']);
    expect(pc.port, 47800);
    expect(pc.token, 'tok');
    expect(PcEntry.qrWantsBluetooth(raw), isFalse);
  });

  test('parses the Bluetooth connect QR code', () {
    const raw = 'pcremote://connect?n=My%20PC&id=abc123&tk=tok&via=bt';
    final pc = PcEntry.fromQr(raw)!;
    expect(pc.hosts, isEmpty);
    expect(pc.bluetooth, isTrue);
    expect(PcEntry.qrWantsBluetooth(raw), isTrue);
  });

  test('rejects other QR codes', () {
    expect(PcEntry.fromQr('http://10.0.0.5:47800/install'), isNull);
    expect(PcEntry.fromQr('hello'), isNull);
  });

  List<int> header(int len) => [0x50, 0x52, 0x46, 0x31, len >> 24 & 255, len >> 16 & 255, len >> 8 & 255, len & 255];
  List<List<int>> notifications(List<int> frame, int size) {
    final all = [...header(frame.length), ...frame];
    return [for (var i = 0; i < all.length; i += size) all.sublist(i, (i + size).clamp(0, all.length))];
  }

  test('rebuilds Bluetooth screen frames from notifications', () {
    final got = <Uint8List>[];
    final a = FrameAssembler(got.add);
    final f1 = List<int>.generate(1000, (i) => i % 251);
    final f2 = List<int>.generate(300, (i) => (i * 7) % 256);
    for (final n in [...notifications(f1, 241), ...notifications(f2, 241)]) {
      a.add(n);
    }
    expect(got, [f1, f2]);
  });

  test('recovers when a piece of a frame is lost', () {
    final got = <Uint8List>[];
    final a = FrameAssembler(got.add);
    final f1 = List<int>.generate(1000, (i) => i % 200);
    final f2 = List<int>.generate(700, (i) => (i * 3) % 256);
    final n1 = notifications(f1, 200)..removeAt(2); // a piece of frame 1 never arrives
    for (final n in [...n1, ...notifications(f2, 200)]) {
      a.add(n);
    }
    expect(got, [f2]); // frame 1 is skipped, frame 2 still arrives intact
  });
}
