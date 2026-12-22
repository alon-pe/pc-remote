import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:crypto/crypto.dart';
import 'package:flutter/foundation.dart';
import 'package:flutter/services.dart';

/// Phone app updates from the GitHub release.
///
/// Each release has latest.json (made by publish.cmd on the PC) with the phone app's version and the APK's SHA-256.
/// The APK is downloaded, checked against that checksum, and handed to Android's installer. Android itself refuses
/// an update that isn't signed with the same release key as the installed app, so a fake file can't replace it.
class PhoneUpdate extends ChangeNotifier {
  PhoneUpdate._();
  static final instance = PhoneUpdate._();

  /// Where the release files are (tests point it at a local server).
  @visibleForTesting
  static String base = 'https://github.com/alon-pe/pc-remote/releases/latest/download/';

  /// A download that gets nothing for this long has stopped.
  @visibleForTesting
  static Duration stallLimit = const Duration(seconds: 30);
  static const _app = MethodChannel('pcremote/app');

  /// A newer version than this app, once a check found one.
  String? available;
  String? _sha;
  String current = '';

  /// What the latest release has (from the last successful check).
  String? latestPhone, latestPc;
  bool checking = false;
  DateTime? checkedAt;
  String? checkError;

  /// Downloading the new app: bytes so far, and its size when the server says it.
  bool downloading = false;
  int received = 0;
  int? total;

  /// Handing the downloaded app to Android's installer.
  bool installing = false;

  /// 0..1 while downloading a file of known size; null otherwise (the bar then just moves).
  double? get progress {
    final t = total;
    return downloading && t != null && t > 0 ? (received / t).clamp(0.0, 1.0) : null;
  }

  bool get busy => downloading || installing;
  String? error;
  DateTime? _lastCheck;

  /// This app's version (from Android).
  Future<String> loadCurrent() async {
    if (current.isEmpty) {
      try {
        current = ((await _app.invokeMapMethod<String, dynamic>('apk'))?['version'] as String?) ?? '';
        notifyListeners();
      } catch (_) {}
    }
    return current;
  }

  /// Checks at most every 12 hours (the app calls it on start and when it comes back to the front); [force]: now
  /// (Settings' check button). True if a newer version was found.
  Future<bool> check({bool force = false}) async {
    if (checking || busy) return available != null; // a check mid-download could hide the card
    if (!force && _lastCheck != null && DateTime.now().difference(_lastCheck!) < const Duration(hours: 12)) return available != null;
    _lastCheck = DateTime.now();
    checking = true;
    checkError = null;
    notifyListeners();
    try {
      await loadCurrent();
      final json = jsonDecode(await _get(Uri.parse('${base}latest.json'))) as Map<String, dynamic>;
      final phone = json['phone'] as Map<String, dynamic>;
      final v = phone['version'] as String;
      latestPhone = v;
      latestPc = (json['pc'] as Map<String, dynamic>)['version'] as String?;
      checkedAt = DateTime.now();
      if (isNewer(v, current)) {
        available = v;
        _sha = (phone['sha256'] as String).toLowerCase();
      } else {
        available = null;
      }
    } catch (e) {
      // No internet, or no release yet: try again later.
      checkError = "Couldn't reach GitHub. Check the internet connection and try again.";
    } finally {
      checking = false;
      notifyListeners();
    }
    return available != null;
  }

  static Future<String> _get(Uri u) async {
    final c = HttpClient()..connectionTimeout = const Duration(seconds: 15);
    try {
      final rq = await c.getUrl(u);
      final rs = await rq.close();
      if (rs.statusCode != 200) throw HttpException('HTTP ${rs.statusCode}', uri: u);
      return await rs.transform(utf8.decoder).join();
    } finally {
      c.close();
    }
  }

  /// Downloads the APK, checks it, and opens Android's "update this app?" screen. The card shows the progress
  /// ([received] of [total]); a download that gets nothing for [stallLimit] stops with an [error] and Try again.
  /// A second tap while it runs does nothing.
  Future<void> install() async {
    if (available == null || busy) return;
    error = null;
    downloading = true;
    received = 0;
    total = null;
    notifyListeners();
    final c = HttpClient()..connectionTimeout = const Duration(seconds: 15);
    IOSink? out;
    try {
      final path = await _app.invokeMethod<String>('updatePath');
      final f = File(path!);
      final rs = await (await c.getUrl(Uri.parse('${base}PcRemote.apk'))).close().timeout(stallLimit);
      if (rs.statusCode != 200) throw HttpException('HTTP ${rs.statusCode}');
      total = rs.contentLength > 0 ? rs.contentLength : null;
      notifyListeners();
      final sink = out = f.openWrite();
      var shown = DateTime.now();
      await for (final chunk in rs.timeout(stallLimit)) {
        sink.add(chunk);
        received += chunk.length;
        final now = DateTime.now();
        if (now.difference(shown) >= const Duration(milliseconds: 150)) {
          shown = now;
          notifyListeners();
        }
      }
      out = null;
      await sink.close();
      final sha = (await sha256.bind(f.openRead()).first).toString();
      if (sha != _sha) {
        await f.delete();
        throw const FormatException("The downloaded file doesn't match the release. Tap Try again.");
      }
      downloading = false;
      installing = true;
      notifyListeners();
      final r = await _app.invokeMethod<String>('install');
      if (r == 'settings') {
        error = 'Allow PC Remote to install apps (the switch Android just opened), then come back and tap Try again.';
      }
    } on TimeoutException {
      error = 'The download stopped: nothing arrived for ${stallLimit.inSeconds} seconds. '
          'Check the internet connection and tap Try again.';
    } on FormatException catch (e) {
      error = e.message;
    } catch (e) {
      error = "The update didn't download. Check the internet connection and tap Try again.";
    } finally {
      try {
        await out?.close();
      } catch (_) {}
      c.close(force: true);
      downloading = false;
      installing = false;
      notifyListeners();
    }
  }

  /// True if version [a] (like 1.6.10) is newer than [b] (like 1.6.9).
  static bool isNewer(String a, String b) {
    List<int> p(String s) => s.split('+').first.split('.').map((x) => int.tryParse(x) ?? 0).toList();
    final x = p(a), y = p(b);
    for (var i = 0; i < 3; i++) {
      final xi = i < x.length ? x[i] : 0, yi = i < y.length ? y[i] : 0;
      if (xi != yi) return xi > yi;
    }
    return false;
  }
}
