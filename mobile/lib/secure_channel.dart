import 'dart:convert';
import 'dart:math';
import 'dart:typed_data';

import 'package:crypto/crypto.dart' as hashes;
import 'package:cryptography/cryptography.dart' as native;
import 'package:pointycastle/export.dart';

/// Encrypted channel to the PC (docs/PROTOCOL.md "Encryption (protocol v2)"):
/// P-256 ECDH → HKDF-SHA256 → AES-256-GCM with per direction × stream counters.
/// The PC signs the handshake with its long-term identity key, which the phone pins.

final _p256 = ECDomainParameters('secp256r1');

/// The PC's key didn't match the one this phone paired with.
class PcIdentityChanged implements Exception {
  PcIdentityChanged(this.expected, this.actual);
  final String expected, actual;
  @override
  String toString() => "This isn't the PC you paired with (its security key changed).";
}

/// The PC answered with the old, unencrypted protocol.
class PcNeedsUpdate implements Exception {
  @override
  String toString() => 'Update PC Remote on the PC: this phone app needs the newer, encrypted connection.';
}

SecureRandom _secureRandom() {
  final r = Random.secure();
  return FortunaRandom()..seed(KeyParameter(Uint8List.fromList(List.generate(32, (_) => r.nextInt(256)))));
}

BigInt _toBig(List<int> bytes) => bytes.fold(BigInt.zero, (a, b) => (a << 8) | BigInt.from(b));

Uint8List _toBytes(BigInt v, int length) {
  final out = Uint8List(length);
  for (var i = length - 1; i >= 0; i--) {
    out[i] = (v & BigInt.from(0xff)).toInt();
    v = v >> 8;
  }
  return out;
}

/// A fresh P-256 key for one connection.
class EphemeralKey {
  EphemeralKey._(this.d, this.publicRaw);
  final BigInt d;

  /// 65-byte uncompressed point (04‖X‖Y).
  final Uint8List publicRaw;

  factory EphemeralKey.generate() {
    final gen = ECKeyGenerator()..init(ParametersWithRandom(ECKeyGeneratorParameters(_p256), _secureRandom()));
    final pair = gen.generateKeyPair();
    final priv = pair.privateKey;
    final pub = pair.publicKey;
    return EphemeralKey._(priv.d!, pub.Q!.getEncoded(false));
  }

  /// For tests: a key from a known private scalar.
  factory EphemeralKey.fromScalar(List<int> scalar) {
    final d = _toBig(scalar);
    return EphemeralKey._(d, (_p256.G * d)!.getEncoded(false));
  }

  /// ECDH: the X coordinate of d × other (32 bytes).
  Uint8List agree(Uint8List otherRaw) {
    final q = _p256.curve.decodePoint(otherRaw);
    if (q == null) throw const FormatException('Bad public key');
    return _toBytes((q * d)!.x!.toBigInteger()!, 32);
  }
}

/// A signing key for one Watch a phone session: the watching phone answers the sharing phone's "hi" like a PC
/// does, signing its half of the handshake. The sharing phone pins it (fp= in the link the code gives it).
class IdentityKey {
  IdentityKey._(this._d, this.spki);
  final BigInt _d;

  /// SubjectPublicKeyInfo DER (P-256), like the PC's identity key.
  final Uint8List spki;

  static final _spkiPrefix = Uint8List.fromList([
    0x30, 0x59, 0x30, 0x13, 0x06, 0x07, 0x2a, 0x86, 0x48, 0xce, 0x3d, 0x02, 0x01, 0x06, 0x08, 0x2a, 0x86, 0x48, //
    0xce, 0x3d, 0x03, 0x01, 0x07, 0x03, 0x42, 0x00,
  ]);

  factory IdentityKey.generate() {
    final k = EphemeralKey.generate();
    return IdentityKey._(k.d, Uint8List.fromList([..._spkiPrefix, ...k.publicRaw]));
  }

  String get fingerprint => identityFingerprint(spki);

  /// DER ECDSA-SHA256 signature of [message] (what [verifyHandshake] checks).
  Uint8List sign(String message) {
    final signer = ECDSASigner(SHA256Digest(), HMac(SHA256Digest(), 64))
      ..init(true, PrivateKeyParameter<ECPrivateKey>(ECPrivateKey(_d, _p256)));
    final sig = signer.generateSignature(Uint8List.fromList(utf8.encode(message))) as ECSignature;
    List<int> intDer(BigInt v) {
      var b = _toBytes(v, 32).toList();
      while (b.length > 1 && b[0] == 0 && b[1] < 0x80) {
        b = b.sublist(1);
      }
      if (b[0] >= 0x80) b = [0, ...b];
      return [0x02, b.length, ...b];
    }

    final body = [...intDer(sig.r), ...intDer(sig.s)];
    return Uint8List.fromList([0x30, body.length, ...body]);
  }
}

/// SHA-256 of the PC's identity key (SPKI DER), lowercase hex. Matches the QR code's fp=.
String identityFingerprint(Uint8List spki) => hashes.sha256.convert(spki).toString();

/// Verifies the PC's handshake signature (DER ECDSA-SHA256) with its identity key (SPKI DER).
bool verifyHandshake(Uint8List spki, String message, Uint8List sigDer) {
  try {
    // P-256 SPKI ends with the 65-byte uncompressed point.
    final q = _p256.curve.decodePoint(spki.sublist(spki.length - 65));
    final signer = ECDSASigner(SHA256Digest())..init(false, PublicKeyParameter<ECPublicKey>(ECPublicKey(q, _p256)));
    return signer.verifySignature(Uint8List.fromList(utf8.encode(message)), _parseDerSignature(sigDer));
  } catch (_) {
    return false;
  }
}

ECSignature _parseDerSignature(Uint8List der) {
  var i = 0;
  int readLen() {
    var len = der[i++];
    if (len & 0x80 != 0) {
      final n = len & 0x7f;
      len = 0;
      for (var k = 0; k < n; k++) {
        len = (len << 8) | der[i++];
      }
    }
    return len;
  }

  if (der[i++] != 0x30) throw const FormatException('Bad signature');
  readLen();
  if (der[i++] != 0x02) throw const FormatException('Bad signature');
  final rl = readLen();
  final r = _toBig(der.sublist(i, i + rl));
  i += rl;
  if (der[i++] != 0x02) throw const FormatException('Bad signature');
  final sl = readLen();
  final s = _toBig(der.sublist(i, i + sl));
  return ECSignature(r, s);
}

Uint8List _hmac(List<int> key, List<int> data) => Uint8List.fromList(hashes.Hmac(hashes.sha256, key).convert(data).bytes);

/// HKDF-SHA256 (RFC 5869).
Uint8List hkdf(List<int> ikm, List<int> salt, List<int> info, int length) {
  final prk = _hmac(salt, ikm);
  final out = BytesBuilder();
  var t = <int>[];
  for (var i = 1; out.length < length; i++) {
    t = _hmac(prk, [...t, ...info, i]);
    out.add(t);
  }
  return Uint8List.fromList(out.takeBytes().sublist(0, length));
}

class SecureChannel {
  SecureChannel._(this._sendKey, this._recvKey, this._sendDir, this._recvDir);

  static const jsonStream = 0, frameStream = 1;
  static const _up = 1, _down = 2;

  final KeyParameter _sendKey, _recvKey;
  final int _sendDir, _recvDir;
  final _sendCounter = [0, 0];
  final _lastRecv = [-1, -1];
  int badBlobs = 0;
  bool get tooManyBad => badBlobs >= 3;

  /// kUp / kDown from the ECDH secret and both ephemeral keys (phone's first).
  static (Uint8List up, Uint8List down) deriveKeys(Uint8List shared, Uint8List phoneEpk, Uint8List pcEpk) {
    final salt = hashes.sha256.convert([...phoneEpk, ...pcEpk]).bytes;
    final okm = hkdf(shared, salt, utf8.encode('pcremote-v2 keys'), 64);
    return (okm.sublist(0, 32), okm.sublist(32));
  }

  /// The phone's end: sends with kUp, receives with kDown.
  factory SecureChannel.phone(Uint8List up, Uint8List down) => SecureChannel._(KeyParameter(up), KeyParameter(down), _up, _down);

  /// For tests: the PC's end.
  factory SecureChannel.pc(Uint8List up, Uint8List down) => SecureChannel._(KeyParameter(down), KeyParameter(up), _down, _up);

  static Uint8List _nonce(int stream, int counter) {
    final n = Uint8List(12);
    n[0] = stream;
    ByteData.sublistView(n).setUint64(4, counter);
    return n;
  }

  /// Sealed blob = counter (8, BE) ‖ ciphertext ‖ tag (16).
  Uint8List seal(int stream, List<int> plaintext) {
    final counter = _sendCounter[stream]++;
    final gcm = GCMBlockCipher(AESEngine())
      ..init(true, AEADParameters(_sendKey, 128, _nonce(stream, counter), Uint8List.fromList([_sendDir, stream])));
    final ct = gcm.process(Uint8List.fromList(plaintext));
    final out = Uint8List(8 + ct.length);
    ByteData.sublistView(out).setUint64(0, counter);
    out.setRange(8, out.length, ct);
    return out;
  }

  static final _nativeGcm = native.AesGcm.with256bits();
  native.SecretKey? _recvKeyNative, _sendKeyNative;

  /// [seal] for screen frames with the phone's hardware AES (sharing this phone's screen: camera pictures are big).
  /// The counter is taken now, so send the results in the order this was called.
  Future<Uint8List> sealFrame(List<int> plaintext) async {
    const stream = frameStream;
    final counter = _sendCounter[stream]++;
    _sendKeyNative ??= native.SecretKey(_sendKey.key);
    final box = await _nativeGcm.encrypt(plaintext, secretKey: _sendKeyNative!, nonce: _nonce(stream, counter), aad: [_sendDir, stream]);
    final out = Uint8List(8 + box.cipherText.length + 16);
    ByteData.sublistView(out).setUint64(0, counter);
    out.setRange(8, 8 + box.cipherText.length, box.cipherText);
    out.setRange(8 + box.cipherText.length, out.length, box.mac.bytes);
    return out;
  }

  /// Opens a screen frame with the phone's hardware AES (via cryptography_flutter; much faster than the
  /// pure-Dart path, which matters for Wi-Fi screen view). Same checks as [open].
  Future<Uint8List?> openFrame(Uint8List blob) async {
    const stream = frameStream;
    if (blob.length < 24) {
      badBlobs++;
      return null;
    }
    final counter = ByteData.sublistView(blob).getUint64(0);
    if (counter <= _lastRecv[stream]) {
      badBlobs++;
      return null;
    }
    try {
      _recvKeyNative ??= native.SecretKey(_recvKey.key);
      final box = native.SecretBox(
        Uint8List.sublistView(blob, 8, blob.length - 16),
        nonce: _nonce(stream, counter),
        mac: native.Mac(Uint8List.sublistView(blob, blob.length - 16)),
      );
      final pt = await _nativeGcm.decrypt(box, secretKey: _recvKeyNative!, aad: [_recvDir, stream]);
      if (counter <= _lastRecv[stream]) return null; // another copy got here first
      _lastRecv[stream] = counter;
      return Uint8List.fromList(pt);
    } catch (_) {
      badBlobs++;
      return null;
    }
  }

  /// The plaintext, or null for a tampered, replayed or malformed blob.
  Uint8List? open(int stream, Uint8List blob) {
    if (stream > 1 || blob.length < 24) {
      badBlobs++;
      return null;
    }
    final counter = ByteData.sublistView(blob).getUint64(0);
    if (counter <= _lastRecv[stream]) {
      badBlobs++;
      return null;
    }
    try {
      final gcm = GCMBlockCipher(AESEngine())
        ..init(false, AEADParameters(_recvKey, 128, _nonce(stream, counter), Uint8List.fromList([_recvDir, stream])));
      final pt = gcm.process(Uint8List.sublistView(blob, 8));
      _lastRecv[stream] = counter;
      return pt;
    } catch (_) {
      badBlobs++;
      return null;
    }
  }
}
