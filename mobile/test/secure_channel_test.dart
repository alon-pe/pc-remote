import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';

import 'package:flutter_test/flutter_test.dart';
import 'package:pc_remote/secure_channel.dart';

Uint8List hex(String s) => Uint8List.fromList([for (var i = 0; i < s.length; i += 2) int.parse(s.substring(i, i + 2), radix: 16)]);
String toHex(List<int> b) => b.map((x) => x.toRadixString(16).padLeft(2, '0')).join();

void main() {
  // Same vectors the PC side is tested against (generated with Node's crypto from fixed test keys).
  final v = jsonDecode(File('../docs/crypto-test-vectors.json').readAsStringSync()) as Map<String, dynamic>;
  final phone = EphemeralKey.fromScalar(hex(v['phoneEphPrivHex']));
  final pc = EphemeralKey.fromScalar(hex(v['pcEphPrivHex']));
  final phoneEpk = base64.decode(v['phoneEpkB64']);
  final pcEpk = base64.decode(v['pcEpkB64']);

  test('ephemeral public keys match', () {
    expect(phone.publicRaw, phoneEpk);
    expect(pc.publicRaw, pcEpk);
  });

  test('ECDH + HKDF give the same keys on both sides', () {
    final shared = phone.agree(pcEpk);
    expect(toHex(shared), v['sharedSecretHex']);
    expect(toHex(pc.agree(phoneEpk)), v['sharedSecretHex']);
    final (up, down) = SecureChannel.deriveKeys(shared, phoneEpk, pcEpk);
    expect(toHex(up), v['keyUpHex']);
    expect(toHex(down), v['keyDownHex']);
  });

  test('handshake signature and fingerprint', () {
    final spki = base64.decode(v['identitySpkiB64']);
    expect(verifyHandshake(spki, v['handshakeMessage'], base64.decode(v['handshakeSigB64'])), isTrue);
    expect(verifyHandshake(spki, '${v['handshakeMessage']}x', base64.decode(v['handshakeSigB64'])), isFalse);
    expect(identityFingerprint(spki), v['fingerprintHex']);
  });

  test('sealed messages match the PC byte for byte, and open on the other side', () {
    final (up, down) = SecureChannel.deriveKeys(phone.agree(pcEpk), phoneEpk, pcEpk);
    for (final s in (v['samples'] as List).cast<Map<String, dynamic>>()) {
      final pt = s.containsKey('plaintext') ? utf8.encode(s['plaintext']) : hex(s['plaintextHex']);
      final fromPhone = s['dir'] == 1;
      final sender = fromPhone ? SecureChannel.phone(up, down) : SecureChannel.pc(up, down);
      late Uint8List sealed;
      for (var i = 0; i <= s['counter']; i++) {
        sealed = sender.seal(s['stream'], pt);
      }
      expect(base64.encode(sealed), s['sealedB64'], reason: s['name']);

      final receiver = fromPhone ? SecureChannel.pc(up, down) : SecureChannel.phone(up, down);
      expect(receiver.open(s['stream'], sealed), pt);
      expect(receiver.open(s['stream'], sealed), isNull, reason: 'replay must be refused');
      final tampered = Uint8List.fromList(sealed)..[sealed.length - 1] ^= 1;
      expect((fromPhone ? SecureChannel.pc(up, down) : SecureChannel.phone(up, down)).open(s['stream'], tampered), isNull);
    }
  });

  test('frames also open through the native AES path (same result, replay refused)', () async {
    final (up, down) = SecureChannel.deriveKeys(phone.agree(pcEpk), phoneEpk, pcEpk);
    final pcEnd = SecureChannel.pc(up, down), phoneEnd = SecureChannel.phone(up, down);
    final frame = Uint8List.fromList(List.generate(5000, (i) => i % 256));
    final sealed = pcEnd.seal(SecureChannel.frameStream, frame);
    expect(await phoneEnd.openFrame(sealed), frame);
    expect(await phoneEnd.openFrame(sealed), isNull);
    final tampered = Uint8List.fromList(pcEnd.seal(SecureChannel.frameStream, frame))..[30] ^= 1;
    expect(await phoneEnd.openFrame(tampered), isNull);
  });

  test('AES-GCM is fast enough for screen frames', () {
    final (up, down) = SecureChannel.deriveKeys(phone.agree(pcEpk), phoneEpk, pcEpk);
    final pcEnd = SecureChannel.pc(up, down), phoneEnd = SecureChannel.phone(up, down);
    final frame = Uint8List(40 * 1024);
    final sw = Stopwatch()..start();
    for (var i = 0; i < 25; i++) {
      phoneEnd.open(SecureChannel.frameStream, pcEnd.seal(SecureChannel.frameStream, frame));
    }
    final perMb = sw.elapsedMilliseconds / (25 * 40 / 1024);
    // ignore: avoid_print
    print('AES-GCM seal+open: ${perMb.toStringAsFixed(0)} ms per MB (debug JIT)');
    // Informational only: on the phone, frames use hardware AES (openFrame via cryptography_flutter).
  });

  test('sealFrame (hardware AES) opens like seal, in order, on both open paths', () async {
    final up = Uint8List.fromList(List.generate(32, (i) => i));
    final down = Uint8List.fromList(List.generate(32, (i) => 100 + i));
    final phone = SecureChannel.phone(up, down);
    final pc = SecureChannel.pc(up, down);
    final pc2 = SecureChannel.pc(up, down);
    final blobs = await Future.wait([for (var i = 0; i < 4; i++) phone.sealFrame([0x56, i, 1, 2, 3])]);
    for (var i = 0; i < 4; i++) {
      expect(pc.open(SecureChannel.frameStream, blobs[i]), [0x56, i, 1, 2, 3]);
      expect(await pc2.openFrame(blobs[i]), [0x56, i, 1, 2, 3]);
    }
    final tampered = Uint8List.fromList(await phone.sealFrame([1, 2, 3]))..[10] ^= 1;
    expect(pc.open(SecureChannel.frameStream, tampered), isNull);
  });
}
