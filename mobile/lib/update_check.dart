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

  static const base = 'https://github.com/alon-pe/pc-remote/releases/latest/download/';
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

  /// 0..1 while downloading; null otherwise.
  double? progress;
  bool installing = false;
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
    if (checking) return available != null;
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

  /// Downloads the APK, checks it, and opens Android's "update this app?" screen.
  Future<void> install() async {
    if (available == null || progress != null || installing) return;
    error = null;
    progress = 0;
    notifyListeners();
    final c = HttpClient()..connectionTimeout = const Duration(seconds: 15);
    try {
      final path = await _app.invokeMethod<String>('updatePath');
      final f = File(path!);
      final rs = await (await c.getUrl(Uri.parse('${base}PcRemote.apk'))).close();
      if (rs.statusCode != 200) throw HttpException('HTTP ${rs.statusCode}');
      final total = rs.contentLength;
      var done = 0;
      final out = f.openWrite();
      await for (final chunk in rs) {
        out.add(chunk);
        done += chunk.length;
        if (total > 0) {
          progress = done / total;
          notifyListeners();
        }
      }
      await out.close();
      final sha = (await sha256.bind(f.openRead()).first).toString();
      if (sha != _sha) {
        await f.delete();
        throw const FormatException("The downloaded file doesn't match the release.");
      }
      progress = null;
      installing = true;
      notifyListeners();
      final r = await _app.invokeMethod<String>('install');
      if (r == 'settings') {
        error = 'Allow PC Remote to install apps (the switch Android just opened), then come back and tap Update again.';
      }
    } catch (e) {
      error = "The update didn't download: $e";
    } finally {
      c.close();
      progress = null;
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
