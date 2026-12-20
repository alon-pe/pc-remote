import 'dart:io';

import 'package:flutter/services.dart';

import 'models.dart';

/// PC Remote links: `pcremote://connect?…` (a phone's Connect code) and `pcremote://join?…` (an invite link).
/// Chat apps don't make them tappable, so a shared message says to copy it and open PC Remote (it offers to connect).
class Links {
  static const _ch = MethodChannel('pcremote/links');

  /// Calls [onLink] for links that arrive while the app is running, and [onShared] for photos, files or a link
  /// shared from another app (its Share menu › PC Remote).
  static void listen(void Function(String link) onLink, {void Function(Object? shared)? onShared}) {
    _ch.setMethodCallHandler((call) async {
      if (call.method == 'open' && call.arguments is String) onLink(call.arguments as String);
      if (call.method == 'shared') onShared?.call(call.arguments);
    });
  }

  /// What another app shared when it opened PC Remote (only once), or null.
  static Future<Object?> initialShare() async {
    try {
      return await _ch.invokeMethod<Object>('initialShare');
    } catch (_) {
      return null;
    }
  }

  /// The link the app was opened with (only once), or null.
  static Future<String?> initial() async {
    try {
      return await _ch.invokeMethod<String>('initial');
    } catch (_) {
      return null;
    }
  }

  /// Android's share sheet (WhatsApp, SMS, mail…).
  static Future<void> share(String text, {String title = 'Share'}) async {
    try {
      await _ch.invokeMethod('share', {'text': text, 'title': title});
    } catch (_) {}
  }

  /// Finds a PC Remote link anywhere in a pasted text ("Control LAPTOP with PC Remote: pcremote://join?…").
  /// Null if there's none.
  /// A message to send with a pcremote:// link: chat apps (WhatsApp, SMS…) don't make those tappable, so it says
  /// how to use it. Other text is sent as it is.
  static String withHowTo(String text, String pcName) {
    final link = findIn(text);
    if (link == null || text.contains('open PC Remote')) return text;
    return 'Connect to $pcName with PC Remote: copy this whole message, then open PC Remote on your phone '
        '(it offers to connect), or tap the link if it opens.\n\n$text';
  }

  static String? findIn(String text) {
    final m = RegExp(r'pcremote://\S+').firstMatch(text);
    if (m == null) return null;
    // Trailing punctuation from a sentence isn't part of the link.
    final link = m.group(0)!.replaceFirst(RegExp(r'[).,;!?"\]]+$'), '');
    return normalize(link);
  }

  /// A scanned or shared `pcremote://` link as it is; null if it isn't one.
  static String? normalize(String raw) {
    final s = raw.trim();
    return s.startsWith('pcremote://') ? s : null;
  }

  /// An IPv4 address as 8 hex digits (172.28.0.209 → ac1c00d1); other addresses unchanged.
  static String packAddress(String ip) {
    final a = InternetAddress.tryParse(ip);
    if (a == null || a.type != InternetAddressType.IPv4) return ip;
    return a.rawAddress.map((b) => b.toRadixString(16).padLeft(2, '0')).join();
  }

  /// The other way: 8 hex digits back to a dotted address; anything else unchanged (older links are dotted).
  static String unpackAddress(String h) {
    if (!RegExp(r'^[0-9a-fA-F]{8}$').hasMatch(h)) return h;
    return [for (var i = 0; i < 8; i += 2) int.parse(h.substring(i, i + 2), radix: 16)].join('.');
  }

  /// A link another phone can use to reach [pc] (its addresses on this network and, when the PC allows it,
  /// over the internet). No pairing token: the PC still asks for its password (if any) and, over the internet,
  /// for approval on the PC.
  static String? shareLinkFor(PcEntry pc) {
    if (pc.id.startsWith('ble:') || pc.id.startsWith('ip:')) return null;
    if (pc.remoteKey == null && pc.hosts.isEmpty) return null;
    final q = <String, String>{
      'n': pc.name,
      'id': pc.id,
      if (pc.fingerprint != null) 'fp': pc.fingerprint!,
      if (pc.remoteKey != null) 'rk': pc.remoteKey!,
      'via': 'wifi',
      // Without dots (ac1c00d1 = 172.28.0.209): chat apps make a dotted address inside the link a web link of its own.
      if (pc.hosts.isNotEmpty) 'h': pc.hosts.take(4).map(packAddress).join(','),
      if (pc.hosts.isNotEmpty) 'p': '${pc.port}',
    };
    return 'pcremote://connect?${Uri(queryParameters: q).query}';
  }
}
