import 'dart:async';
import 'dart:convert';

import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:pc_remote/connection.dart';
import 'package:pc_remote/models.dart';
import 'package:pc_remote/secure_channel.dart';
import 'package:pc_remote/transport.dart';
import 'package:pc_remote/unlock.dart';

/// A link where the test plays the PC: [onSend] gets each message and may answer with [reply].
class FakeTransport implements Transport {
  @override
  SecureChannel? secure;
  final sent = <Map<String, dynamic>>[];
  final _messages = StreamController<Map<String, dynamic>>.broadcast();
  final _done = Completer<void>();
  void Function(Map<String, dynamic> msg)? onSend;

  void reply(Map<String, dynamic> m) => scheduleMicrotask(() => _messages.add(m));

  @override
  String get label => 'Test';
  @override
  bool get supportsScreen => false;
  @override
  Stream<Map<String, dynamic>> get messages => _messages.stream;
  @override
  Stream<Uint8List> get frames => const Stream.empty();
  @override
  Future<void> get done => _done.future;
  @override
  Future<void> send(Map<String, dynamic> msg) async {
    sent.add(msg);
    onSend?.call(msg);
  }

  @override
  Future<void> close() async {
    if (!_done.isCompleted) _done.complete();
    await _messages.close();
  }
}

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  final messenger = TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger;

  /// The fake Keystore: method calls made, keys that exist, and what `sign` should do.
  late List<MethodCall> calls;
  late Set<String> keys;
  late Future<Object?> Function(MethodCall) onSign;

  setUp(() {
    calls = [];
    keys = {};
    onSign = (c) async => base64.encode([0x30, 0x01, 0x02]);
    messenger.setMockMethodCallHandler(BiometricKeys.channel, (call) async {
      calls.add(call);
      final alias = (call.arguments as Map)['alias'] as String?;
      switch (call.method) {
        case 'createKey':
          keys.add(alias!);
          return base64.encode([1, 2, 3, 4]);
        case 'hasKey':
          return keys.contains(alias);
        case 'deleteKey':
          keys.remove(alias);
          return null;
        case 'sign':
          if (!keys.contains(alias)) throw PlatformException(code: 'NO_KEY');
          return onSign(call);
      }
      return null;
    });
  });
  tearDown(() => messenger.setMockMethodCallHandler(BiometricKeys.channel, null));

  PcConnection connect(FakeTransport t, {Map<String, dynamic> welcome = const {}}) =>
      PcConnection.forTest(PcEntry(id: 'pc-42', name: 'Desk PC'), t, welcome: welcome);

  group('protocol', () {
    test('message shapes', () {
      expect(UnlockProtocol.keyAlias('pc-42'), 'pcremote-unlock-pc-42');
      expect(UnlockProtocol.enroll('UFVC'), {'t': 'unlock_enroll', 'pub': 'UFVC'});
      expect(UnlockProtocol.challenge(), {'t': 'unlock_challenge'});
      expect(UnlockProtocol.unlock('U0lH'), {'t': 'unlock', 'sig': 'U0lH'});
      expect(UnlockProtocol.remove(), {'t': 'unlock_remove'});
    });

    test('signed payload is UTF-8 of pcremote-unlock|<pcId>|<nonce>', () {
      final bytes = UnlockProtocol.signedBytes('pc-42', 'q83v+A==');
      expect(utf8.decode(bytes), 'pcremote-unlock|pc-42|q83v+A==');
      expect(UnlockProtocol.signedBytes('pć', 'n'), utf8.encode('pcremote-unlock|pć|n'));
    });

    test('status parsing', () {
      expect(UnlockStatus.parse('off'), UnlockStatus.off);
      expect(UnlockStatus.parse('untrusted'), UnlockStatus.untrusted);
      expect(UnlockStatus.parse('pending'), UnlockStatus.pending);
      expect(UnlockStatus.parse('ready'), UnlockStatus.ready);
      expect(UnlockStatus.parse(null), UnlockStatus.unsupported);
      expect(UnlockStatus.parse('weird'), UnlockStatus.unsupported);
    });

    test('platform errors map to distinct failures', () {
      UnlockFailure kind(String code) => BiometricKeys.fromPlatform(PlatformException(code: code)).kind;
      expect(kind('CANCELLED'), UnlockFailure.cancelled);
      expect(kind('NO_BIOMETRICS'), UnlockFailure.noFingerprint);
      expect(kind('KEY_INVALIDATED'), UnlockFailure.keyInvalidated);
      expect(kind('LOCKOUT'), UnlockFailure.lockout);
      expect(kind('NO_KEY'), UnlockFailure.notSetUp);
      expect(kind('NO_HARDWARE'), UnlockFailure.noHardware);
      expect(kind('SOMETHING'), UnlockFailure.other);
    });
  });

  group('connection state', () {
    test('welcome and broadcasts update locked and unlock status', () async {
      final t = FakeTransport();
      final c = connect(t, welcome: {'unlock': 'pending', 'locked': true});
      expect(c.unlockStatus, UnlockStatus.pending);
      expect(c.locked, isTrue);

      var notified = 0;
      c.addListener(() => notified++);
      t.reply({'t': 'locked', 'on': false});
      await pumpEventQueue();
      expect(c.locked, isFalse);
      t.reply({'t': 'unlock_status', 'unlock': 'ready'});
      await pumpEventQueue();
      expect(c.unlockStatus, UnlockStatus.ready);
      expect(notified, 2);
      c.dispose();
    });

    test('old PC without the field is unsupported', () {
      final c = connect(FakeTransport());
      expect(c.unlockStatus, UnlockStatus.unsupported);
      expect(c.locked, isFalse);
      c.dispose();
    });
  });

  group('flow', () {
    test('set up: makes a key and enrolls it; pending until approved', () async {
      final t = FakeTransport();
      final c = connect(t, welcome: {'unlock': 'untrusted'});
      t.onSend = (m) {
        if (m['t'] == 'unlock_enroll') t.reply({'t': 'unlock_enroll', 'ok': true, 'pending': true});
      };
      final u = FingerprintUnlock(c);
      expect(await u.setUp(), UnlockStatus.pending);
      expect(calls.single.method, 'createKey');
      expect(calls.single.arguments, {'alias': 'pcremote-unlock-pc-42'});
      expect(t.sent.single, {'t': 'unlock_enroll', 'pub': base64.encode([1, 2, 3, 4])});
      expect(c.unlockStatus, UnlockStatus.pending);
      expect(u.status, UnlockStatus.pending);
    });

    test('set up: already trusted PC answers pending:false -> ready', () async {
      final t = FakeTransport();
      final c = connect(t, welcome: {'unlock': 'untrusted'});
      t.onSend = (m) => t.reply({'t': 'unlock_enroll', 'ok': true, 'pending': false});
      expect(await FingerprintUnlock(c).setUp(), UnlockStatus.ready);
      expect(c.unlockStatus, UnlockStatus.ready);
    });

    test('set up: PC refuses with a reason', () async {
      final t = FakeTransport();
      final c = connect(t, welcome: {'unlock': 'off'});
      t.onSend = (m) => t.reply({'t': 'unlock_enroll', 'ok': false, 'reason': 'Fingerprint unlock is off on this PC.'});
      await expectLater(
          FingerprintUnlock(c).setUp(),
          throwsA(isA<UnlockException>()
              .having((e) => e.kind, 'kind', UnlockFailure.pc)
              .having((e) => e.message, 'message', 'Fingerprint unlock is off on this PC.')));
    });

    test('unlock: challenge -> sign the right bytes -> unlock', () async {
      keys.add('pcremote-unlock-pc-42');
      final t = FakeTransport();
      final c = connect(t, welcome: {'unlock': 'ready', 'locked': true});
      t.onSend = (m) {
        if (m['t'] == 'unlock_challenge') t.reply({'t': 'unlock_challenge', 'nonce': 'Tk9OQ0U='});
        if (m['t'] == 'unlock') t.reply({'t': 'unlock', 'ok': true});
      };
      final u = FingerprintUnlock(c);
      await u.refresh();
      final steps = <UnlockStep>[];
      u.addListener(() => steps.add(u.step));

      expect(await u.unlock(), isTrue);
      expect(steps, [UnlockStep.challenge, UnlockStep.fingerprint, UnlockStep.unlocking, UnlockStep.done]);

      final sign = calls.lastWhere((c) => c.method == 'sign');
      final args = sign.arguments as Map;
      expect(args['alias'], 'pcremote-unlock-pc-42');
      expect(utf8.decode(base64.decode(args['data'] as String)), 'pcremote-unlock|pc-42|Tk9OQ0U=');
      expect(args['title'], 'Unlock Desk PC');
      expect(t.sent, [
        {'t': 'unlock_challenge'},
        {'t': 'unlock', 'sig': base64.encode([0x30, 0x01, 0x02])},
      ]);
      expect(u.message, isNull);
    });

    test('unlock: cancelling the fingerprint prompt is quiet and sends nothing', () async {
      keys.add('pcremote-unlock-pc-42');
      final t = FakeTransport();
      final c = connect(t, welcome: {'unlock': 'ready', 'locked': true});
      t.onSend = (m) => t.reply({'t': 'unlock_challenge', 'nonce': 'bg=='});
      onSign = (_) async => throw PlatformException(code: 'CANCELLED', message: 'User canceled');
      final u = FingerprintUnlock(c);
      expect(await u.unlock(), isFalse);
      expect(u.step, UnlockStep.failed);
      expect(u.failure, UnlockFailure.cancelled);
      expect(u.message, isNull);
      expect(t.sent.map((m) => m['t']), ['unlock_challenge']);
      u.reset();
      expect(u.step, UnlockStep.idle);
    });

    test('unlock: invalidated key is deleted and set-up is offered again', () async {
      keys.add('pcremote-unlock-pc-42');
      final t = FakeTransport();
      final c = connect(t, welcome: {'unlock': 'ready', 'locked': true});
      t.onSend = (m) => t.reply({'t': 'unlock_challenge', 'nonce': 'bg=='});
      onSign = (_) async => throw PlatformException(code: 'KEY_INVALIDATED');
      final u = FingerprintUnlock(c);
      expect(await u.unlock(), isFalse);
      expect(u.failure, UnlockFailure.keyInvalidated);
      expect(u.message, contains('fingerprints on this phone changed'));
      expect(keys, isEmpty);
      expect(u.hasKey, isFalse);
      expect(u.status, UnlockStatus.untrusted);
    });

    test('unlock: no fingerprint enrolled', () async {
      keys.add('pcremote-unlock-pc-42');
      final t = FakeTransport();
      final c = connect(t, welcome: {'unlock': 'ready', 'locked': true});
      t.onSend = (m) => t.reply({'t': 'unlock_challenge', 'nonce': 'bg=='});
      onSign = (_) async => throw PlatformException(code: 'NO_BIOMETRICS');
      final u = FingerprintUnlock(c);
      expect(await u.unlock(), isFalse);
      expect(u.failure, UnlockFailure.noFingerprint);
      expect(u.message, contains('No fingerprint'));
      expect(keys, isNotEmpty); // the key itself is still fine
    });

    test('unlock: PC refuses the challenge', () async {
      keys.add('pcremote-unlock-pc-42');
      final t = FakeTransport();
      final c = connect(t, welcome: {'unlock': 'ready', 'locked': true});
      t.onSend = (m) => t.reply({'t': 'unlock_challenge', 'error': 'The PC is not locked.'});
      final u = FingerprintUnlock(c);
      expect(await u.unlock(), isFalse);
      expect(u.failure, UnlockFailure.pc);
      expect(u.message, 'The PC is not locked.');
      expect(calls.where((c) => c.method == 'sign'), isEmpty);
    });

    test('unlock: PC no longer trusts this phone', () async {
      keys.add('pcremote-unlock-pc-42');
      final t = FakeTransport();
      final c = connect(t, welcome: {'unlock': 'ready', 'locked': true});
      t.onSend = (m) {
        if (m['t'] == 'unlock_challenge') t.reply({'t': 'unlock_challenge', 'nonce': 'bg=='});
        if (m['t'] == 'unlock') t.reply({'t': 'unlock', 'ok': false, 'code': 'untrusted', 'reason': 'This phone was removed on the PC.'});
      };
      final u = FingerprintUnlock(c);
      expect(await u.unlock(), isFalse);
      expect(u.failure, UnlockFailure.notTrusted);
      expect(u.message, 'This phone was removed on the PC.');
      expect(c.unlockStatus, UnlockStatus.untrusted);
    });

    test('unlock: wrong signature / Windows refused', () async {
      keys.add('pcremote-unlock-pc-42');
      final t = FakeTransport();
      final c = connect(t, welcome: {'unlock': 'ready', 'locked': true});
      t.onSend = (m) {
        if (m['t'] == 'unlock_challenge') t.reply({'t': 'unlock_challenge', 'nonce': 'bg=='});
        if (m['t'] == 'unlock') t.reply({'t': 'unlock', 'ok': false, 'reason': 'Windows rejected the saved password.'});
      };
      final u = FingerprintUnlock(c);
      expect(await u.unlock(), isFalse);
      expect(u.failure, UnlockFailure.pc);
      expect(u.message, 'Windows rejected the saved password.');
      expect(c.unlockStatus, UnlockStatus.ready);
    });

    test('unlock: link drops while waiting for the PC', () async {
      keys.add('pcremote-unlock-pc-42');
      final t = FakeTransport();
      final c = connect(t, welcome: {'unlock': 'ready', 'locked': true});
      t.onSend = (m) => scheduleMicrotask(t.close);
      final u = FingerprintUnlock(c);
      expect(await u.unlock(), isFalse);
      expect(u.failure, UnlockFailure.timeout);
      expect(u.message, contains("didn't answer"));
    });

    test('key missing on the phone shows as not set up even if the PC says ready', () async {
      final c = connect(FakeTransport(), welcome: {'unlock': 'ready'});
      final u = FingerprintUnlock(c);
      await u.refresh();
      expect(u.status, UnlockStatus.untrusted);
    });

    test('remove deletes the key and tells the PC', () async {
      keys.add('pcremote-unlock-pc-42');
      final t = FakeTransport();
      final c = connect(t, welcome: {'unlock': 'ready'});
      t.onSend = (m) => t.reply({'t': 'unlock_remove', 'ok': true});
      final u = FingerprintUnlock(c);
      await u.remove();
      expect(keys, isEmpty);
      expect(t.sent.single, {'t': 'unlock_remove'});
      expect(c.unlockStatus, UnlockStatus.untrusted);
    });
  });
}
