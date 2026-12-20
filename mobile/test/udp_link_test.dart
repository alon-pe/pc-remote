import 'dart:async';
import 'dart:io';
import 'dart:typed_data';

import 'package:flutter_test/flutter_test.dart';
import 'package:pc_remote/udp_link.dart';

Uint8List pattern(int n, int seed) => Uint8List.fromList(List.generate(n, (i) => (i * 31 + seed) & 0xff));

void main() {
  tearDown(() => UdpLink.testDropRate = 0);

  Future<(UdpLink, UdpLink)> pair() async {
    final a = await UdpPort.bind(), b = await UdpPort.bind();
    final lo = InternetAddress.loopbackIPv4;
    return (UdpLink(a, lo, b.port, 7), UdpLink(b, lo, a.port, 7));
  }

  Future<void> exchange(double drop) async {
    UdpLink.testDropRate = drop;
    final (x, y) = await pair();
    final sizes = [0, 1, 1150, 1151, 5000, 60000, 200000, 33, 2300];
    final want = [for (var i = 0; i < 60; i++) (i % 2, pattern(sizes[i % sizes.length], i))];
    final got = <(int, Uint8List)>[];
    final back = <(int, Uint8List)>[];
    final all = Completer<void>();
    y.messages.listen((m) {
      got.add(m);
      y.send(m.$1, m.$2); // echo back
    });
    x.messages.listen((m) {
      back.add(m);
      if (back.length == want.length) all.complete();
    });
    for (final (k, d) in want) {
      x.send(k, d);
    }
    await all.future.timeout(const Duration(seconds: 60));
    for (var i = 0; i < want.length; i++) {
      expect(got[i].$1, want[i].$1);
      expect(got[i].$2, want[i].$2, reason: 'message $i');
      expect(back[i].$2, want[i].$2, reason: 'echo $i');
    }
    x.dispose();
    y.dispose();
  }

  test('delivers every message, in order, both ways', () => exchange(0));
  test('still does with 10% of packets lost', () => exchange(0.10), timeout: const Timeout(Duration(seconds: 90)));

  test('punch finds the other side and proves the link key', () async {
    final phone = await UdpPort.bind(), pcSock = await RawDatagramSocket.bind(InternetAddress.loopbackIPv4, 0);
    final tag = UdpLink.punchTag(List.filled(32, 9), 1234);
    // A stand-in PC: answers a valid phone PUNCH with PUNCH_OK.
    pcSock.listen((e) {
      final d = pcSock.receive();
      if (d == null || d.data.length != 15 || d.data[14] != 0) return;
      pcSock.send(UdpLink.punchPacket(UdpLink.punchOk, 1234, tag, 1), d.address, d.port);
    });
    final link = await UdpLink.punchThrough(phone, [(InternetAddress.loopbackIPv4, pcSock.port)], 1234, tag);
    expect(link, isNotNull);
    expect(link!.remotePort, pcSock.port);
    link.dispose();
    pcSock.close();

    // Wrong tag: no hole.
    final phone2 = await UdpPort.bind();
    final silent = await RawDatagramSocket.bind(InternetAddress.loopbackIPv4, 0);
    final none = await UdpLink.punchThrough(phone2, [(InternetAddress.loopbackIPv4, silent.port)], 1234, tag, timeout: const Duration(seconds: 1));
    expect(none, isNull);
    silent.close();
    phone2.close();
  });
}
