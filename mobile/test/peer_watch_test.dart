// Watch a phone, on this machine: the watching side (PeerHost) on loopback, and the sharing side's real code
// (the Connect link → PcConnection.open → login → View phone messages and frames), as after typing the code.
import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';

import 'package:flutter_test/flutter_test.dart';
import 'package:pc_remote/connect_code.dart';
import 'package:pc_remote/connection.dart';
import 'package:pc_remote/models.dart';
import 'package:pc_remote/peer_watch.dart';
import 'package:pc_remote/remote_link.dart';
import 'package:pc_remote/secure_channel.dart';
import 'package:pc_remote/storage.dart';
import 'package:pc_remote/transport.dart';
import 'package:pc_remote/udp_link.dart';
import 'package:shared_preferences/shared_preferences.dart';

void main() {
  setUp(() async {
    SharedPreferences.setMockInitialValues({});
    await Store.init();
  });

  Future<PeerHost> host() async {
    final h = PeerHost(myName: 'Watcher', myId: 'ph-test');
    await h.start(bindTo: InternetAddress.loopbackIPv4, addressesOverride: ['127.0.0.1']);
    return h;
  }

  test('identity key signs what the sharing phone verifies', () {
    final k = IdentityKey.generate();
    for (var i = 0; i < 20; i++) {
      final msg = 'pcremote-hs|a$i|b';
      expect(verifyHandshake(k.spki, msg, k.sign(msg)), isTrue);
      expect(verifyHandshake(k.spki, '${msg}x', k.sign(msg)), isFalse);
    }
    expect(k.fingerprint, identityFingerprint(k.spki));
  });

  test("the code's answer opens on the typing side with the link", () {
    final joiner = EphemeralKey.generate();
    final ans = ConnectCode.answer('123456', 'k1', joiner.publicRaw, 'pcremote://connect?id=ph-x');
    final theirs = base64.decode(ans['epk'] as String);
    final key = ConnectCode.boxKey(joiner.agree(theirs), joiner.publicRaw, theirs, '123456');
    expect(ConnectCode.openBox(key, ans['box'] as String), 'pcremote://connect?id=ph-x');
    final wrong = ConnectCode.boxKey(joiner.agree(theirs), joiner.publicRaw, theirs, '123457');
    expect(ConnectCode.openBox(wrong, ans['box'] as String), isNull);
  });

  test('the sharing phone signs in, shares, pauses and stops; frames are confirmed', () async {
    final h = await host();
    final started = Completer<(int, int)>();
    final frames = <Uint8List>[];
    final states = <bool>[];
    final ended = Completer<String>();
    String? joined;
    h.onJoined = (n) => joined = n;
    h.onStart = (w, hh) => started.complete((w, hh));
    h.onFrame = (p) {
      frames.add(p);
      h.ack();
    };
    h.onState = (paused, _) => states.add(paused);
    h.onEnd = ended.complete;

    final link = h.link;
    expect(Uri.parse(link).queryParameters['share'], '1');
    final pc = PcEntry.fromQr(link)!;
    expect(pc.isPeerPhone, isTrue);
    final c = await PcConnection.open(pc);
    await c.login();
    expect(c.connected, isTrue);
    expect(joined, isNotNull);
    expect(Store.instance.savedPcs.where((p) => p.id == 'ph-test'), isEmpty, reason: 'never saved as a PC');

    var acks = 0;
    c.transport.messages.where((m) => m['t'] == 'pvack').listen((_) => acks++);
    await c.transport.send({'t': 'pv', 'on': true, 'w': 1080, 'h': 2340});
    expect(await started.future.timeout(const Duration(seconds: 3)), (1080, 2340));
    for (var i = 0; i < 5; i++) {
      (c.transport as FrameSender).sendFrame([0x56, i == 0 ? 1 : 0, 4, 56, 9, 36, 0, 0, 0, 1, 0x65, i]);
    }
    await c.transport.send({'t': 'pvstate', 'paused': true, 'why': 'Paused on the phone.'});
    await c.transport.send({'t': 'pvstate', 'paused': false});
    await Future<void>.delayed(const Duration(milliseconds: 400));
    expect(frames.length, 5);
    expect(frames.first[1] & 1, 1);
    expect(acks, 5);
    expect(states, [true, false]);

    await c.transport.send({'t': 'pv', 'on': false});
    expect(await ended.future.timeout(const Duration(seconds: 3)), contains('stopped sharing'));
  });

  test('stopping on the watching phone tells the sharing phone', () async {
    final h = await host();
    final c = await PcConnection.open(PcEntry.fromQr(h.link)!);
    await c.login();
    final off = c.transport.messages.firstWhere((m) => m['t'] == 'pv' && m['on'] == false);
    await h.close();
    expect((await off.timeout(const Duration(seconds: 3)))['reason'], contains('stopped watching'));
  });

  test('a wrong token is refused, and the right phone can still come after', () async {
    final h = await host();
    final good = PcEntry.fromQr(h.link)!;
    final bad = PcEntry.fromQr(h.link)!..token = 'not-the-token-at-all-x';
    final c1 = await PcConnection.open(bad);
    await expectLater(c1.login(), throwsA(isA<PcBusy>()));
    await Future<void>.delayed(const Duration(milliseconds: 200));
    final c2 = await PcConnection.open(good);
    await c2.login();
    expect(c2.connected, isTrue);
    await h.close();
  });

  test('another key in the link (someone else answering) is caught', () async {
    final h = await host();
    final pc = PcEntry.fromQr(h.link)!..fingerprint = IdentityKey.generate().fingerprint;
    await expectLater(PcConnection.open(pc), throwsA(isA<PcIdentityChanged>()));
    await h.close();
  });

  test('the token works once: a second phone is refused', () async {
    final h = await host();
    final c1 = await PcConnection.open(PcEntry.fromQr(h.link)!);
    await c1.login();
    // The slot is taken: the listener doesn't even upgrade a second connection.
    await expectLater(PcConnection.open(PcEntry.fromQr(h.link)!), throwsA(anything));
    await h.close();
  });

  test('a connection that closes before signing in doesn\'t block the right phone', () async {
    final h = await host();
    // The sharing phone tries several addresses at once and closes the ones it doesn't use.
    final stray = await WebSocket.connect('ws://127.0.0.1:${h.port}/ws');
    await Future<void>.delayed(const Duration(milliseconds: 100));
    await stray.close();
    final half = await WebSocket.connect('ws://127.0.0.1:${h.port}/ws'); // stays open, never says hi
    final halfClosed = Completer<void>();
    half.listen((_) {}, onDone: halfClosed.complete, onError: (_) {});
    await Future<void>.delayed(const Duration(milliseconds: 100));
    final c = await PcConnection.open(PcEntry.fromQr(h.link)!);
    await c.login();
    expect(c.connected, isTrue);
    expect(h.viaInternet, isFalse);
    await halfClosed.future.timeout(const Duration(seconds: 3)); // the unused one is closed once a phone signed in
    await h.close();
  });

  test('over the internet: the link has a link key, and the sharing phone gets in through a UDP hole', () async {
    final h = PeerHost(myName: 'Watcher', myId: 'ph-net');
    await h.start(bindTo: InternetAddress.loopbackIPv4, addressesOverride: [], ipv6Override: []);
    final q = Uri.parse(h.link).queryParameters;
    expect(q['rk'], isNotNull);
    expect(q.containsKey('h'), isFalse, reason: 'no Wi-Fi address: the sharing phone goes straight to the internet');
    final pc = PcEntry.fromQr(h.link)!;
    expect(pc.hasWifi, isFalse);
    expect(pc.remoteKey, q['rk']);

    final started = Completer<void>();
    final frames = <Uint8List>[];
    h.onStart = (w, hh) => started.complete();
    h.onFrame = (p) {
      frames.add(p);
      h.ack();
    };

    // The sharing phone's knock (as RemoteLink.knock makes it), answered without the meeting point.
    final port = await UdpPort.bind();
    const cid = 424242;
    final offer = (await h.answerKnock({
      't': 'knock',
      'id': 'k1',
      'ts': DateTime.now().millisecondsSinceEpoch ~/ 1000,
      'udp': ['127.0.0.1:${port.port}'],
      'cid': cid,
    }, stun: false))!;
    expect(offer['t'], 'offer');
    expect(offer['re'], 'k1');
    expect(offer['cid'], cid);
    final theirUdp = [
      for (final s in (offer['udp'] as List).cast<String>())
        (InternetAddress(s.substring(0, s.lastIndexOf(':'))), int.parse(s.substring(s.lastIndexOf(':') + 1))),
    ];
    final c = await PcConnection.open(pc,
        offer: RemoteOffer(
          ws: (offer['addrs'] as List).cast<String>(),
          udp: theirUdp,
          port: port,
          connId: cid,
          punchTag: UdpLink.punchTag(RemoteLink(pc.remoteKey!).authKey, cid),
        ));
    expect(c.transport, isA<UdpTransport>());
    await c.login();
    expect(h.viaInternet, isTrue);

    var acks = 0;
    c.transport.messages.where((m) => m['t'] == 'pvack').listen((_) => acks++);
    await c.transport.send({'t': 'pv', 'on': true, 'w': 1080, 'h': 2340});
    await started.future.timeout(const Duration(seconds: 3));
    final big = List<int>.generate(20000, (i) => i & 0xFF); // several UDP segments
    for (var i = 0; i < 3; i++) {
      (c.transport as FrameSender).sendFrame([0x56, i == 0 ? 1 : 0, 4, 56, 9, 36, ...big]);
    }
    // Sealed and sent one after another; give a busy test machine time.
    for (var i = 0; i < 100 && (frames.length < 3 || acks < 3); i++) {
      await Future<void>.delayed(const Duration(milliseconds: 100));
    }
    expect(frames.length, 3);
    expect(frames.first.length, 6 + big.length);
    expect(acks, 3);
    await h.close();
    await c.disconnect();
  });

  test('an old knock gets no answer', () async {
    final h = await host();
    final offer = await h.answerKnock({'t': 'knock', 'id': 'old', 'ts': DateTime.now().millisecondsSinceEpoch ~/ 1000 - 600}, stun: false);
    expect(offer, isNull);
    await h.close();
  });
}
