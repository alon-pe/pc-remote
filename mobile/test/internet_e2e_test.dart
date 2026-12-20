// End to end against a real PC Remote (not run by default):
//   start PC Remote with the switches from tests/pc/internet.mjs, then
//   PCREMOTE_E2E=1 flutter test test/internet_e2e_test.dart
// Knocks on ntfy.sh, punches a UDP hole to the PC (WebSocket addresses left out on purpose), signs in over it
// and receives H.264 video packets through the hole.
import 'dart:io';

import 'package:flutter_test/flutter_test.dart';
import 'package:pc_remote/connection.dart';
import 'package:pc_remote/models.dart';
import 'package:pc_remote/remote_link.dart';
import 'package:pc_remote/storage.dart';
import 'package:pc_remote/udp_link.dart';
import 'package:shared_preferences/shared_preferences.dart';

import 'remote_link_test.dart' show testKey;

void main() {
  final run = Platform.environment['PCREMOTE_E2E'] == '1';

  test('phone reaches the PC through a punched UDP hole', () async {
    SharedPreferences.setMockInitialValues({});
    await Store.init();
    final knock = await RemoteLink(testKey).knock();
    expect(knock.udp, isNotEmpty, reason: 'the PC offered UDP addresses');
    // Only the hole: no WebSocket addresses.
    final offer = RemoteOffer(ws: const [], udp: knock.udp, port: knock.port, connId: knock.connId, punchTag: knock.punchTag);
    final pc = PcEntry(id: 'e2e', name: 'PC', remoteKey: testKey);
    final c = await PcConnection.open(pc, offer: offer);
    expect(c.transport.label, 'Internet');
    await c.login();
    expect(c.connected, isTrue);
    // Optional: lose some of the phone's packets (acks too), so the PC has to resend.
    UdpLink.testDropRate = double.tryParse(Platform.environment['PCREMOTE_E2E_DROP'] ?? '') ?? 0;

    // Video through the hole: big keyframes are split into many UDP segments and put back together.
    final packets = <int>[];
    final sub = c.frames.listen((f) {
      packets.add(f.length);
      c.ackFrame();
    });
    c.startScreen(video: true, maxWidth: 1280);
    await Future<void>.delayed(const Duration(seconds: 4));
    await sub.cancel();
    expect(packets, isNotEmpty);
    expect(packets.first, greaterThan(10000), reason: 'first packet is a whole keyframe');
    // ignore: avoid_print
    print('UDP: ${packets.length} video packets, first ${packets.first} bytes');
    UdpLink.testDropRate = 0;
    await c.disconnect();
  }, skip: !run, timeout: const Timeout(Duration(seconds: 60)));
}
