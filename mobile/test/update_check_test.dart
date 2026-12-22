import 'dart:convert';
import 'dart:io';

import 'package:crypto/crypto.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:pc_remote/update_check.dart';

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();

  test('version comparison', () {
    expect(PhoneUpdate.isNewer('1.6.9', '1.6.8'), isTrue);
    expect(PhoneUpdate.isNewer('1.6.10', '1.6.9'), isTrue); // numbers, not text
    expect(PhoneUpdate.isNewer('1.7.0', '1.6.12'), isTrue);
    expect(PhoneUpdate.isNewer('1.6.8', '1.6.8'), isFalse);
    expect(PhoneUpdate.isNewer('1.6.7', '1.6.8'), isFalse);
    expect(PhoneUpdate.isNewer('1.6.9', '1.6.8+57'), isTrue);
    expect(PhoneUpdate.isNewer('1.6.8', ''), isTrue);
  });

  group('download', () {
    late HttpServer server;
    late Directory dir;
    final apk = List<int>.generate(3 * 1024 * 1024, (i) => (i * 7) & 0xFF);
    var mode = 'sized'; // sized | unsized | stall | wrong
    var installs = 0;

    setUp(() async {
      HttpOverrides.global = null; // the test binding answers every request with 400; this test talks to a local server
      dir = await Directory.systemTemp.createTemp('pcr-update');
      installs = 0;
      server = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
      server.listen((rq) async {
        final r = rq.response;
        if (rq.uri.path.endsWith('latest.json')) {
          r.write(jsonEncode({
            'pc': {'version': '9.0.0', 'file': 'PcRemote-Setup.exe', 'sha256': '00'},
            'phone': {'version': '9.0.0', 'file': 'PcRemote.apk', 'sha256': sha256.convert(apk).toString()},
          }));
          await r.close();
          return;
        }
        if (mode == 'sized') r.contentLength = apk.length;
        if (mode == 'stall') {
          r.contentLength = apk.length;
          r.add(apk.sublist(0, 1000));
          await r.flush();
          await Future<void>.delayed(const Duration(seconds: 3)); // longer than the test's stall limit
          try {
            await r.close();
          } catch (_) {}
          return;
        }
        for (var o = 0; o < apk.length; o += 256 * 1024) {
          final piece = apk.sublist(o, (o + 256 * 1024).clamp(0, apk.length));
          r.add(mode == 'wrong' && o == 0 ? [for (final b in piece) b ^ 1] : piece);
          await r.flush();
        }
        await r.close();
      });
      PhoneUpdate.base = 'http://127.0.0.1:${server.port}/';
      PhoneUpdate.stallLimit = const Duration(milliseconds: 700);
      TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger.setMockMethodCallHandler(const MethodChannel('pcremote/app'),
          (call) async {
        switch (call.method) {
          case 'apk':
            return {'version': '1.6.11'};
          case 'updatePath':
            return '${dir.path}/update.apk';
          case 'install':
            installs++;
            return 'ok';
        }
        return null;
      });
    });

    tearDown(() async {
      await server.close(force: true);
      try {
        await dir.delete(recursive: true);
      } catch (_) {}
    });

    Future<List<(bool, double?, int)>> run(PhoneUpdate u) async {
      expect(await u.check(force: true), isTrue);
      final seen = <(bool, double?, int)>[];
      void listener() => seen.add((u.downloading, u.progress, u.received));
      u.addListener(listener);
      final first = u.install();
      expect(u.busy, isTrue);
      await u.install(); // a second tap while it runs does nothing
      await first;
      u.removeListener(listener);
      return seen;
    }

    test('size known: percent goes up to 100, then the installer opens', () async {
      mode = 'sized';
      final u = PhoneUpdate.instance;
      final seen = await run(u);
      expect(installs, 1);
      expect(u.error, isNull);
      expect(u.busy, isFalse);
      expect(u.total, apk.length);
      expect(u.received, apk.length);
      final percents = seen.where((s) => s.$1 && s.$2 != null).map((s) => s.$2!).toList();
      expect(percents, isNotEmpty);
      for (var i = 1; i < percents.length; i++) {
        expect(percents[i], greaterThanOrEqualTo(percents[i - 1]));
      }
      expect(File('${dir.path}/update.apk').lengthSync(), apk.length);
    });

    test('size unknown: no percent (the bar just moves), megabytes still count up', () async {
      mode = 'unsized';
      final u = PhoneUpdate.instance;
      final seen = await run(u);
      expect(installs, 1);
      expect(u.total, isNull);
      expect(seen.where((s) => s.$1).every((s) => s.$2 == null), isTrue);
      expect(u.received, apk.length);
    });

    test('nothing arrives for a while: stops with Try again', () async {
      mode = 'stall';
      final u = PhoneUpdate.instance;
      await run(u);
      expect(installs, 0);
      expect(u.busy, isFalse);
      expect(u.error, contains('stopped'));
    });

    test("a changed file isn't installed", () async {
      mode = 'wrong';
      final u = PhoneUpdate.instance;
      await run(u);
      expect(installs, 0);
      expect(u.error, contains("doesn't match"));
      expect(File('${dir.path}/update.apk').existsSync(), isFalse);
    });
  });
}
