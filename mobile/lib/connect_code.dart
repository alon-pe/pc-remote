import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:math';
import 'dart:typed_data';

import 'package:crypto/crypto.dart' as hashes;
import 'package:pointycastle/export.dart';

import 'secure_channel.dart' show EphemeralKey, hkdf;

/// Connecting with a 6-digit code (docs/PROTOCOL.md, "Connect codes"), phone side. The PC shows the code
/// (Home › Code); this phone posts a fresh public key on a meeting-point topic derived from the code, and the PC
/// answers with its Connect link (the same as its QR code), sealed with a key from both sides' keys and the code.
/// The PC still asks its user to allow this phone when it connects.
class ConnectCode {
  static const meetingPoint = 'https://ntfy.sh';
  static final _aad = utf8.encode('pcremote-code-v1');

  /// The 6 digits in [typed] ("482 915", "482-915"), or null.
  static String? clean(String typed) {
    final d = typed.replaceAll(RegExp(r'[^0-9]'), '');
    return d.length == 6 ? d : null;
  }

  static String topicFor(String code) =>
      'pcc${hashes.sha256.convert(utf8.encode('pcremote-code|$code')).toString().substring(0, 40)}';

  static Uint8List boxKey(Uint8List shared, Uint8List joinerEpk, Uint8List holderEpk, String code) =>
      hkdf(shared, hashes.sha256.convert([...joinerEpk, ...holderEpk]).bytes, utf8.encode('pcremote-code|$code'), 32);

  /// The holder's answer to a knock (what the PC sends): its own public key and [link], sealed for the knocker.
  static Map<String, dynamic> answer(String code, String knockId, Uint8List joinerEpk, String link) {
    final mine = EphemeralKey.generate();
    final key = boxKey(mine.agree(joinerEpk), joinerEpk, mine.publicRaw, code);
    final r = Random.secure();
    final nonce = Uint8List.fromList(List.generate(12, (_) => r.nextInt(256)));
    final gcm = GCMBlockCipher(AESEngine())..init(true, AEADParameters(KeyParameter(key), 128, nonce, Uint8List.fromList(_aad)));
    final ct = gcm.process(Uint8List.fromList(utf8.encode(jsonEncode({'link': link}))));
    return {
      't': 'codeoffer',
      're': knockId,
      'epk': base64.encode(mine.publicRaw),
      'box': base64Url.encode([...nonce, ...ct]).replaceAll('=', ''),
    };
  }

  /// Makes a random 6-digit code.
  static String newCode() => Random.secure().nextInt(1000000).toString().padLeft(6, '0');

  /// Holds [code] (Watch a phone): waits for a device to knock with it, answers with [link] and returns the
  /// knocker's name. Null when [stop] completes first or after [lifetime].
  static Future<String?> hold(String code, String link,
      {required Future<void> stop, Duration lifetime = const Duration(minutes: 10)}) async {
    final url = '$meetingPoint/${topicFor(code)}';
    var since = '${DateTime.now().millisecondsSinceEpoch ~/ 1000 - 5}';
    var stopped = false;
    stop.then((_) => stopped = true);
    final end = DateTime.now().add(lifetime);
    final http = HttpClient()..connectionTimeout = const Duration(seconds: 8);
    try {
      while (!stopped && DateTime.now().isBefore(end)) {
        String text;
        try {
          final g = await http.getUrl(Uri.parse('$url/json?poll=1&since=$since'));
          text = await (await g.close().timeout(const Duration(seconds: 8))).transform(utf8.decoder).join();
        } catch (_) {
          await Future<void>.delayed(const Duration(seconds: 2));
          continue;
        }
        for (final line in const LineSplitter().convert(text)) {
          Map<String, dynamic> evt, m;
          try {
            evt = jsonDecode(line) as Map<String, dynamic>;
            since = evt['id'] as String? ?? since;
            m = jsonDecode(evt['message'] as String? ?? '') as Map<String, dynamic>;
          } catch (_) {
            continue;
          }
          if (stopped || m['t'] != 'codeknock') continue; // our own answer comes back too
          final ts = m['ts'] is num ? (m['ts'] as num).toInt() : 0;
          if ((DateTime.now().millisecondsSinceEpoch ~/ 1000 - ts).abs() > 120) continue;
          Uint8List epk;
          try {
            epk = base64.decode(m['epk'] as String);
          } catch (_) {
            continue;
          }
          if (epk.length != 65 || epk[0] != 4 || m['id'] is! String) continue;
          try {
            final req = await http.postUrl(Uri.parse(url));
            req.write(jsonEncode(answer(code, m['id'] as String, epk, link)));
            await (await req.close().timeout(const Duration(seconds: 10))).drain<void>();
          } catch (_) {
            continue;
          }
          final n = '${m['n'] ?? ''}';
          return n.length > 40 ? n.substring(0, 40) : n;
        }
        if (!stopped) await Future<void>.delayed(const Duration(milliseconds: 1500));
      }
      return null;
    } finally {
      http.close(force: true);
    }
  }

  /// Opens the PC's sealed answer; null if it doesn't open with [key].
  static String? openBox(Uint8List key, String box) {
    try {
      final b = base64Url.decode(box.padRight(box.length + (4 - box.length % 4) % 4, '='));
      if (b.length < 28) return null;
      final gcm = GCMBlockCipher(AESEngine())
        ..init(false, AEADParameters(KeyParameter(key), 128, Uint8List.sublistView(b, 0, 12), Uint8List.fromList(_aad)));
      final m = jsonDecode(utf8.decode(gcm.process(Uint8List.sublistView(b, 12)))) as Map<String, dynamic>;
      return m['link'] as String?;
    } catch (_) {
      return null;
    }
  }

  /// Posts a knock for [code] and waits for the PC's Connect link (`pcremote://connect?…`).
  /// Throws [CodeNotAnswered] when no PC answers, [CodeOffline] when the meeting point can't be reached.
  static Future<String> join(String code, {required String deviceName, Duration timeout = const Duration(seconds: 15)}) async {
    final key = EphemeralKey.generate();
    final r = Random.secure();
    final id = base64Url.encode(List.generate(8, (_) => r.nextInt(256))).replaceAll('=', '');
    final url = '$meetingPoint/${topicFor(code)}';
    final http = HttpClient()..connectionTimeout = const Duration(seconds: 8);
    try {
      String since;
      try {
        final req = await http.postUrl(Uri.parse(url));
        req.write(jsonEncode({
          't': 'codeknock',
          'id': id,
          'epk': base64.encode(key.publicRaw),
          'kind': 'phone',
          'n': deviceName,
          'ts': DateTime.now().millisecondsSinceEpoch ~/ 1000,
        }));
        final resp = await req.close().timeout(const Duration(seconds: 10));
        final posted = jsonDecode(await resp.transform(utf8.decoder).join()) as Map<String, dynamic>;
        since = posted['id'] as String? ?? '30s';
      } catch (_) {
        throw CodeOffline();
      }
      final end = DateTime.now().add(timeout);
      while (DateTime.now().isBefore(end)) {
        await Future<void>.delayed(const Duration(milliseconds: 900));
        String text;
        try {
          final g = await http.getUrl(Uri.parse('$url/json?poll=1&since=$since'));
          text = await (await g.close().timeout(const Duration(seconds: 8))).transform(utf8.decoder).join();
        } catch (_) {
          continue;
        }
        for (final line in const LineSplitter().convert(text)) {
          Map<String, dynamic> m;
          try {
            m = jsonDecode((jsonDecode(line) as Map<String, dynamic>)['message'] as String? ?? '') as Map<String, dynamic>;
          } catch (_) {
            continue;
          }
          if (m['t'] != 'codeoffer' || m['re'] != id) continue;
          try {
            final theirs = base64.decode(m['epk'] as String);
            if (theirs.length != 65 || theirs[0] != 4) continue;
            final link = openBox(boxKey(key.agree(theirs), key.publicRaw, theirs, code), m['box'] as String? ?? '');
            if (link != null && link.startsWith('pcremote://')) return link;
          } catch (_) {
            continue;
          }
        }
      }
      throw CodeNotAnswered();
    } finally {
      http.close(force: true);
    }
  }
}

class CodeNotAnswered implements Exception {
  @override
  String toString() => 'Nothing answered that code. Check the digits, or make a new code on the PC or the other phone (codes work once, for 10 minutes).';
}

class CodeOffline implements Exception {
  @override
  String toString() => "Couldn't reach the internet meeting point (ntfy.sh). Codes need internet on the phone (Wi-Fi or mobile data).";
}
