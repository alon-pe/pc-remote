import 'dart:convert';
import 'dart:typed_data';

import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:pc_remote/connection.dart';
import 'package:pc_remote/files.dart';
import 'package:pc_remote/models.dart';
import 'package:pc_remote/storage.dart';
import 'package:shared_preferences/shared_preferences.dart';

import 'unlock_test.dart' show FakeTransport;

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  setUp(() async {
    SharedPreferences.setMockInitialValues({});
    await Store.init();
  });

  PcConnection conn(FakeTransport t) =>
      PcConnection.forTest(PcEntry(id: 'pc1', name: 'LAPTOP'), t, welcome: {'t': 'welcome', 'keys': ['files', 'text']});

  test('the welcome says the PC takes files and links', () {
    final c = conn(FakeTransport());
    expect(c.canSendFiles, isTrue);
    expect(c.canSendText, isTrue);
  });

  test('sending a file to the PC: pieces in order, acked, rebuilt exactly', () async {
    final t = FakeTransport();
    final c = conn(t);
    final file = Uint8List.fromList(List.generate(130000, (i) => i * 7 % 251)); // 3 pieces of 48 KB
    final got = BytesBuilder();
    int? size;
    // The PC: accepts, acks every piece, says done when the end arrives.
    t.onSend = (m) {
      switch (m['t']) {
        case 'file':
          size = m['size'] as int;
          t.reply({'t': 'fack', 'id': m['id'], 'seq': -1});
        case 'fchunk':
          got.add(base64Decode(m['data'] as String));
          t.reply({'t': 'fack', 'id': m['id'], 'seq': m['seq']});
        case 'fend':
          t.reply({'t': 'fdone', 'id': m['id'], 'ok': got.length == size});
      }
    };
    var pos = 0;
    final percents = <int>[];
    final err = await FileSend(c,
        open: (_) async => 1,
        close: (_) async {},
        read: (_, max) async {
          if (pos >= file.length) return null;
          final end = (pos + max).clamp(0, file.length);
          final b = Uint8List.sublistView(file, pos, end);
          pos = end;
          return b;
        }).send(PhoneFile(uri: 'content://x', name: 'photo.jpg', size: file.length), progress: percents.add);
    expect(err, isNull);
    expect(size, file.length);
    expect(got.toBytes(), file);
    expect(percents.last, 100);
    expect(t.sent.where((m) => m['t'] == 'fchunk').length, 3);
  });

  test('refused on the PC: the reason comes back', () async {
    final t = FakeTransport();
    final c = conn(t);
    t.onSend = (m) {
      if (m['t'] == 'file') t.reply({'t': 'fdone', 'id': m['id'], 'ok': false, 'reason': 'Not accepted on the PC.'});
    };
    final err = await FileSend(c, open: (_) async => 1, close: (_) async {}, read: (_, __) async => null)
        .send(const PhoneFile(uri: 'content://x', name: 'a.txt', size: 5));
    expect(err, 'Not accepted on the PC.');
  });

  test('receiving from the PC: asks the first time, saves, then no more asking; refused tells the PC', () async {
    final t = FakeTransport();
    final c = conn(t);
    // The Android side, in memory.
    final written = <int, BytesBuilder>{};
    var nextId = 1;
    TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger.setMockMethodCallHandler(const MethodChannel('pcremote/files'), (call) async {
      final a = call.arguments as Map? ?? const {};
      switch (call.method) {
        case 'create':
          written[nextId] = BytesBuilder();
          return nextId++;
        case 'write':
          written[a['id'] as int]!.add(a['data'] as Uint8List);
          return null;
        case 'finish':
          return {'uri': 'content://downloads/${a['id']}', 'name': 'report.pdf'};
        case 'abort':
          return null;
      }
      return null;
    });
    var asked = 0;
    var allow = true;
    final saved = <String>[];
    final r = FileReceive(c, ask: (name, size) async {
      asked++;
      return allow;
    }, onSaved: (name, uri, mime) => saved.add('$name $mime'))
      ..start();

    Future<void> pcSends(int id, List<int> bytes) async {
      t.reply({'t': 'file', 'id': id, 'name': 'report.pdf', 'size': bytes.length});
      await Future<void>.delayed(const Duration(milliseconds: 20));
      t.reply({'t': 'fchunk', 'id': id, 'seq': 0, 'data': base64Encode(bytes)});
      t.reply({'t': 'fend', 'id': id});
      await Future<void>.delayed(const Duration(milliseconds: 40));
    }

    await pcSends(1, [1, 2, 3, 4]);
    expect(asked, 1);
    expect(saved, ['report.pdf application/pdf']);
    expect(written[1]!.toBytes(), [1, 2, 3, 4]);
    expect(t.sent.where((m) => m['t'] == 'fdone').last, {'t': 'fdone', 'id': 1, 'ok': true});
    expect(Store.instance.filesFromPcs, ['pc1']);

    await pcSends(2, [9]);
    expect(asked, 1); // allowed before: not asked again
    expect(saved.length, 2);

    // Another PC, refused.
    final t2 = FakeTransport();
    final c2 = PcConnection.forTest(PcEntry(id: 'pc2', name: 'OTHER'), t2, welcome: {'t': 'welcome'});
    allow = false;
    FileReceive(c2, ask: (_, __) async => allow, onSaved: (_, __, ___) {}).start();
    t2.reply({'t': 'file', 'id': 7, 'name': 'x.bin', 'size': 1});
    await Future<void>.delayed(const Duration(milliseconds: 20));
    expect(t2.sent.last, {'t': 'fdone', 'id': 7, 'ok': false, 'reason': 'Not accepted on the phone.'});
    await r.stop();
  });

  test('shared from another app: files or a link', () {
    final s = SharedItems.fromMap({
      'text': null,
      'files': [
        {'uri': 'content://a', 'name': 'a.jpg', 'size': 10, 'mime': 'image/jpeg'},
        {'uri': 'content://b', 'name': 'b.jpg', 'size': 20},
      ],
    })!;
    expect(s.describe, '2 files');
    final l = SharedItems.fromMap({'text': ' https://example.com/x ', 'files': []})!;
    expect(l.isLink, isTrue);
    expect(l.describe, 'a link');
    expect(SharedItems.fromMap({'text': '', 'files': []}), isNull);
  });
}
