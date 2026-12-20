import 'dart:typed_data';

import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:pc_remote/connection.dart';
import 'package:pc_remote/models.dart';
import 'package:pc_remote/video.dart';

import 'unlock_test.dart' show FakeTransport;

/// A video packet as the PC sends it: 'V' ‖ flags ‖ w ‖ h ‖ access unit.
Uint8List packet({required bool key, int w = 1280, int h = 800, List<int> au = const [0, 0, 0, 1, 0x65, 1, 2]}) {
  final b = BytesBuilder()
    ..add([0x56, key ? 1 : 0, w >> 8, w & 0xff, h >> 8, h & 0xff])
    ..add(au);
  return b.toBytes();
}

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  final messenger = TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger;
  const channel = MethodChannel('pcremote/video');

  late List<MethodCall> calls;
  late bool Function(MethodCall) feedResult;

  setUp(() {
    calls = [];
    feedResult = (_) => true;
    messenger.setMockMethodCallHandler(channel, (call) async {
      calls.add(call);
      return switch (call.method) {
        'supported' => true,
        'create' => 7,
        'feed' => feedResult(call),
        _ => null,
      };
    });
  });
  tearDown(() => messenger.setMockMethodCallHandler(channel, null));

  PcConnection conn(FakeTransport t) => PcConnection.forTest(PcEntry(id: 'pc', name: 'PC'), t, welcome: {'t': 'welcome'});

  test('video packets go to the decoder with their size and keyframe flag, and are acked', () async {
    final t = FakeTransport();
    final pic = StreamPicture(conn(t));
    await pic.add(packet(key: true));
    await pic.add(packet(key: false, au: [0, 0, 0, 1, 0x41, 9]));

    final feeds = calls.where((c) => c.method == 'feed').toList();
    expect(calls.where((c) => c.method == 'create'), hasLength(1));
    expect(feeds, hasLength(2));
    expect(feeds[0].arguments['id'], 7);
    expect(feeds[0].arguments['w'], 1280);
    expect(feeds[0].arguments['h'], 800);
    expect(feeds[0].arguments['key'], true);
    expect(feeds[1].arguments['key'], false);
    expect(feeds[0].arguments['data'], [0, 0, 0, 1, 0x65, 1, 2]); // header stripped
    expect(t.sent.where((m) => m['t'] == 'ack'), hasLength(2));
    expect(pic.hasPicture, isTrue);
    expect(pic.videoSize, const Size(1280, 800));
    pic.dispose();
    expect(calls.last.method, 'release');
  });

  test('a decoder that lost track asks the PC for a keyframe (not on every packet)', () async {
    final t = FakeTransport();
    final pic = StreamPicture(conn(t));
    feedResult = (_) => false;
    await pic.add(packet(key: false));
    await pic.add(packet(key: false));
    expect(t.sent.where((m) => m['t'] == 'kf'), hasLength(1));
    expect(t.sent.where((m) => m['t'] == 'ack'), hasLength(2)); // still acked, so the PC keeps going
    expect(pic.hasPicture, isFalse);
    pic.dispose();
  });

  test('startScreen asks for video only when told to', () {
    final t = FakeTransport();
    final c = conn(t);
    c.startScreen(video: true);
    c.startScreen();
    final scr = t.sent.where((m) => m['t'] == 'scr').toList();
    expect(scr[0]['vc'], ['h264']);
    expect(scr[1].containsKey('vc'), isFalse);
    c.startScreen(video: true, maxWidth: 1280, videoFps: 60); // 720p · 60 fps
    final last = t.sent.where((m) => m['t'] == 'scr').last;
    expect(last['vfps'], 60);
    expect(last['w'], 1280);
  });
}
