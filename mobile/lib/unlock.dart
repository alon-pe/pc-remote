import 'dart:async';
import 'dart:convert';

import 'package:flutter/foundation.dart';
import 'package:flutter/services.dart';

import 'connection.dart';

/// What the PC says about fingerprint unlock for this phone (`welcome.unlock`, `unlock_status.unlock`).
enum UnlockStatus {
  /// The PC didn't say: an older PC Remote without fingerprint unlock.
  unsupported,

  /// Fingerprint unlock isn't installed or is switched off on the PC.
  off,

  /// The PC doesn't know a key for this phone.
  untrusted,

  /// The phone sent its key; the user still has to tick this phone on the PC.
  pending,

  /// The PC trusts this phone's key.
  ready;

  static UnlockStatus parse(Object? v) => switch (v) {
        'off' => off,
        'untrusted' => untrusted,
        'pending' => pending,
        'ready' => ready,
        _ => unsupported,
      };
}

enum UnlockFailure {
  /// The user closed the fingerprint prompt.
  cancelled,

  /// No fingerprint is enrolled on the phone.
  noFingerprint,

  /// No (strong) fingerprint sensor, or it isn't usable right now.
  noHardware,

  /// Too many wrong fingers; the phone locked the sensor for a while.
  lockout,

  /// Fingerprints were added or removed on the phone, so the key is gone for good.
  keyInvalidated,

  /// No key on this phone (never set up, or the app was reinstalled).
  notSetUp,

  /// The PC doesn't trust this phone (yet).
  notTrusted,

  /// The PC answered with an error.
  pc,

  /// The PC didn't answer in time / the link dropped.
  timeout,

  /// Anything else.
  other,
}

class UnlockException implements Exception {
  UnlockException(this.kind, this.message);
  final UnlockFailure kind;
  final String message;
  @override
  String toString() => message;
}

/// The phone side of the `pcremote/biometric_keys` platform channel (Android Keystore + BiometricPrompt).
class BiometricKeys {
  const BiometricKeys([this._channel = channel]);
  static const channel = MethodChannel('pcremote/biometric_keys');
  final MethodChannel _channel;

  /// "ok", "NO_BIOMETRICS", "NO_HARDWARE" or "UNAVAILABLE".
  Future<String> status() => _call<String>('status', const {}).then((v) => v ?? 'UNAVAILABLE');

  /// Makes a new fingerprint-bound EC P-256 key (replacing any old one) and returns its public key,
  /// base64 X.509 SubjectPublicKeyInfo DER.
  Future<String> createKey(String alias) async => (await _call<String>('createKey', {'alias': alias}))!;

  Future<bool> hasKey(String alias) async => await _call<bool>('hasKey', {'alias': alias}) ?? false;

  Future<void> deleteKey(String alias) => _call<void>('deleteKey', {'alias': alias});

  /// Shows the fingerprint prompt and signs [data] with SHA256withECDSA. Returns the base64 DER signature.
  Future<String> sign(String alias, List<int> data, {required String title, String? subtitle}) async =>
      (await _call<String>('sign', {
        'alias': alias,
        'data': base64.encode(data),
        'title': title,
        if (subtitle != null) 'subtitle': subtitle,
      }))!;

  Future<T?> _call<T>(String method, Map<String, Object?> args) async {
    try {
      return await _channel.invokeMethod<T>(method, args);
    } on MissingPluginException {
      throw UnlockException(UnlockFailure.noHardware, 'Fingerprint unlock works on Android phones only.');
    } on PlatformException catch (e) {
      throw fromPlatform(e);
    }
  }

  static UnlockException fromPlatform(PlatformException e) => switch (e.code) {
        'CANCELLED' => UnlockException(UnlockFailure.cancelled, 'Cancelled.'),
        'NO_BIOMETRICS' => UnlockException(UnlockFailure.noFingerprint,
            "No fingerprint is set up on this phone. Add one in the phone's Settings > Security, then try again."),
        'NO_HARDWARE' => UnlockException(UnlockFailure.noHardware, "This phone has no fingerprint sensor that can be used."),
        'UNAVAILABLE' => UnlockException(UnlockFailure.noHardware, 'The fingerprint sensor is not available right now. Try again in a moment.'),
        'LOCKOUT' => UnlockException(UnlockFailure.lockout,
            'Too many attempts. Unlock the phone with its PIN or pattern, or wait a bit, then try again.'),
        'KEY_INVALIDATED' => UnlockException(UnlockFailure.keyInvalidated,
            "The fingerprints on this phone changed, so fingerprint unlock was switched off for safety. Set it up again."),
        'NO_KEY' => UnlockException(UnlockFailure.notSetUp, 'Fingerprint unlock is not set up on this phone.'),
        _ => UnlockException(UnlockFailure.other, e.message ?? 'Fingerprint check failed (${e.code}).'),
      };
}

/// Message shapes for fingerprint unlock (docs/PROTOCOL.md, "Unlock").
abstract final class UnlockProtocol {
  static String keyAlias(String pcId) => 'pcremote-unlock-$pcId';

  static Map<String, dynamic> enroll(String publicKeyB64) => {'t': 'unlock_enroll', 'pub': publicKeyB64};
  static Map<String, dynamic> challenge() => {'t': 'unlock_challenge'};
  static Map<String, dynamic> unlock(String signatureB64) => {'t': 'unlock', 'sig': signatureB64};
  static Map<String, dynamic> remove() => {'t': 'unlock_remove'};

  /// What the phone signs: UTF-8 of `pcremote-unlock|<pcId>|<nonceB64>` (the nonce exactly as the PC sent it).
  static Uint8List signedBytes(String pcId, String nonceB64) => utf8.encode('pcremote-unlock|$pcId|$nonceB64');
}

enum UnlockStep { idle, challenge, fingerprint, unlocking, done, failed }

/// Runs set-up, removal and the unlock itself for one connection.
class FingerprintUnlock extends ChangeNotifier {
  FingerprintUnlock(this.conn, {this.keys = const BiometricKeys()});

  final PcConnection conn;
  final BiometricKeys keys;

  UnlockStep step = UnlockStep.idle;
  UnlockFailure? failure;

  /// What to tell the user about the last unlock attempt (null while idle / working).
  String? message;

  /// Whether a key for this PC exists on the phone (null until [refresh] ran).
  bool? hasKey;

  String get alias => UnlockProtocol.keyAlias(conn.pc.id);
  bool get busy => step == UnlockStep.challenge || step == UnlockStep.fingerprint || step == UnlockStep.unlocking;

  /// What the UI should offer, combining the PC's view with whether the key is still on the phone.
  UnlockStatus get status {
    final s = conn.unlockStatus;
    if ((s == UnlockStatus.pending || s == UnlockStatus.ready) && hasKey == false) return UnlockStatus.untrusted;
    return s;
  }

  Future<void> refresh() async {
    try {
      hasKey = await keys.hasKey(alias);
    } catch (_) {
      hasKey = false;
    }
    _notify();
  }

  /// Makes a fingerprint key and sends its public half to the PC. Returns the PC's verdict
  /// ([UnlockStatus.pending] until the user ticks this phone on the PC).
  Future<UnlockStatus> setUp() async {
    final pub = await keys.createKey(alias);
    hasKey = true;
    _notify();
    final r = await _ask(UnlockProtocol.enroll(pub), 'unlock_enroll');
    if (r['ok'] != true) {
      throw UnlockException(UnlockFailure.pc, r['reason'] as String? ?? "The PC didn't accept this phone.");
    }
    final s = r['pending'] == false ? UnlockStatus.ready : UnlockStatus.pending;
    conn.setUnlockStatus(s);
    return s;
  }

  /// Forgets the key on the phone and asks the PC to forget it too.
  Future<void> remove() async {
    await keys.deleteKey(alias);
    hasKey = false;
    try {
      await _ask(UnlockProtocol.remove(), 'unlock_remove');
    } catch (_) {
      // The phone's key is gone, so the PC's copy is useless anyway.
    }
    conn.setUnlockStatus(UnlockStatus.untrusted);
  }

  /// challenge → fingerprint → unlock. Returns true when the PC says it unlocked. On failure
  /// [failure] and [message] say why.
  Future<bool> unlock() async {
    if (busy) return false;
    failure = null;
    message = null;
    try {
      _set(UnlockStep.challenge);
      final pcId = conn.pc.id;
      final ch = await _ask(UnlockProtocol.challenge(), 'unlock_challenge');
      final nonce = ch['nonce'];
      if (nonce is! String || nonce.isEmpty) {
        if (ch['code'] == 'untrusted') conn.setUnlockStatus(UnlockStatus.untrusted);
        throw UnlockException(
            ch['code'] == 'untrusted' ? UnlockFailure.notTrusted : UnlockFailure.pc, ch['error'] as String? ?? "The PC can't be unlocked right now.");
      }

      _set(UnlockStep.fingerprint);
      final sig = await keys.sign(alias, UnlockProtocol.signedBytes(pcId, nonce),
          title: 'Unlock ${conn.pc.name}', subtitle: 'Touch the fingerprint sensor');

      _set(UnlockStep.unlocking);
      // Signing in can take a few seconds on the PC.
      final r = await _ask(UnlockProtocol.unlock(sig), 'unlock', timeout: const Duration(seconds: 30));
      if (r['ok'] != true) {
        if (r['code'] == 'untrusted') conn.setUnlockStatus(UnlockStatus.untrusted);
        throw UnlockException(
            r['code'] == 'untrusted' ? UnlockFailure.notTrusted : UnlockFailure.pc, r['reason'] as String? ?? "The PC didn't unlock.");
      }
      _set(UnlockStep.done);
      return true;
    } on UnlockException catch (e) {
      failure = e.kind;
      message = e.kind == UnlockFailure.cancelled ? null : e.message;
      if (e.kind == UnlockFailure.keyInvalidated || e.kind == UnlockFailure.notSetUp) {
        // The old key can never sign again: clear it so the UI offers set-up.
        try {
          await keys.deleteKey(alias);
        } catch (_) {}
        hasKey = false;
        conn.setUnlockStatus(UnlockStatus.untrusted);
      }
    } on TimeoutException {
      failure = UnlockFailure.timeout;
      message = "The PC didn't answer. Check it's still connected and try again.";
    } on StateError {
      // The link closed while waiting for the PC's answer.
      failure = UnlockFailure.timeout;
      message = "The PC didn't answer. Check it's still connected and try again.";
    } catch (e) {
      failure = UnlockFailure.other;
      message = 'Unlock failed: $e';
    }
    _set(UnlockStep.failed);
    return false;
  }

  /// Back to idle (e.g. after showing the result).
  void reset() {
    if (busy) return;
    failure = null;
    message = null;
    _set(UnlockStep.idle);
  }

  Future<Map<String, dynamic>> _ask(Map<String, dynamic> msg, String reply, {Duration timeout = const Duration(seconds: 10)}) {
    if (!conn.connected) throw UnlockException(UnlockFailure.timeout, 'Not connected to the PC.');
    return conn.request(msg, {reply}, timeout: timeout);
  }

  void _set(UnlockStep s) {
    step = s;
    _notify();
  }

  bool _disposed = false;
  void _notify() {
    if (!_disposed) notifyListeners();
  }

  @override
  void dispose() {
    _disposed = true;
    super.dispose();
  }
}
