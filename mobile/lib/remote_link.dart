import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:math';
import 'dart:typed_data';

import 'package:crypto/crypto.dart' as hashes;
import 'package:pointycastle/export.dart';

import 'secure_channel.dart' show hkdf;
import 'udp_link.dart';

/// "Access over the internet" (docs/PROTOCOL.md, "Internet access"), phone side.
///
/// The connect QR code carries the PC's link key (`rk`). The phone knocks on a public meeting point
/// (ntfy.sh) under a topic derived from that key; the PC answers with the addresses it can be reached at.
/// Both messages are encrypted with a key derived from the link key, so only phones that scanned the code
/// can read or send them. The connection itself is the normal encrypted one (PC identity still checked).
class RemoteLink {
  RemoteLink(String linkKeyB64Url, {this.meetingPoint = defaultMeetingPoint}) : key = _fromB64Url(linkKeyB64Url);

  static const defaultMeetingPoint = 'https://ntfy.sh';
  static final _aad = utf8.encode('pcremote-rdv-v1');

  final Uint8List key;
  final String meetingPoint;

  String get topic => 'pcr${hashes.sha256.convert([...utf8.encode('pcremote-topic|'), ...key]).toString().substring(0, 40)}';

  Uint8List _derive(String info) => hkdf(key, const [], utf8.encode(info), 32);

  /// The key that proves knowing the link key (auth proof, hole-punch tags).
  Uint8List get authKey => _derive('pcremote-auth');

  /// Where a PC posts "come and connect" invites for one phone (only phones and PCs that know the key and the
  /// phone's id can find or read them).
  String inviteTopic(String phoneId) =>
      'pcr${hashes.sha256.convert([...utf8.encode('pcremote-invite|'), ...key, ...utf8.encode('|$phoneId')]).toString().substring(0, 40)}';

  /// Messages the PC left for [phoneId] since [sinceUnix] (seconds): invites `{t:'invite', id, n, ts}` and links
  /// from "Send to my phone" `{t:'share', id, n, title, text, ts}`, plus `mid`, the meeting point's message id.
  /// Empty when offline.
  Future<List<Map<String, dynamic>>> invites(String phoneId, int sinceUnix) async {
    final http = HttpClient()..connectionTimeout = const Duration(seconds: 8);
    try {
      final r = await http.getUrl(Uri.parse('$meetingPoint/${inviteTopic(phoneId)}/json?poll=1&since=$sinceUnix'));
      final text = await (await r.close().timeout(const Duration(seconds: 8))).transform(utf8.decoder).join();
      final out = <Map<String, dynamic>>[];
      for (final line in const LineSplitter().convert(text)) {
        if (line.isEmpty) continue;
        final evt = jsonDecode(line) as Map<String, dynamic>;
        if (evt['event'] != 'message') continue;
        final m = open(evt['message'] as String? ?? '');
        if (m != null && (m['t'] == 'invite' || m['t'] == 'share')) out.add({...m, 'mid': evt['id']});
      }
      return out;
    } catch (_) {
      return const [];
    } finally {
      http.close(force: true);
    }
  }

  /// The "rk" proof for auth: HMAC-SHA256(auth key, challenge nonce), hex.
  String proof(String nonce) => hashes.Hmac(hashes.sha256, _derive('pcremote-auth')).convert(utf8.encode(nonce)).toString();

  String seal(Map<String, dynamic> msg) {
    final nonce = _random(12);
    final gcm = GCMBlockCipher(AESEngine())
      ..init(true, AEADParameters(KeyParameter(_derive('pcremote-rdv')), 128, nonce, Uint8List.fromList(_aad)));
    final ct = gcm.process(Uint8List.fromList(utf8.encode(jsonEncode(msg))));
    return _b64Url(Uint8List.fromList([...nonce, ...ct]));
  }

  Map<String, dynamic>? open(String text) {
    try {
      final b = _fromB64Url(text.trim());
      if (b.length < 28) return null;
      final gcm = GCMBlockCipher(AESEngine())
        ..init(false, AEADParameters(KeyParameter(_derive('pcremote-rdv')), 128, Uint8List.sublistView(b, 0, 12), Uint8List.fromList(_aad)));
      final pt = gcm.process(Uint8List.sublistView(b, 12));
      return jsonDecode(utf8.decode(pt)) as Map<String, dynamic>;
    } catch (_) {
      return null;
    }
  }

  /// Knocks and waits for the PC's answer: the WebSocket addresses to try and, for hole punching, the PC's UDP
  /// addresses (this phone's UDP socket, already registered with STUN, is in the offer).
  /// Throws [RemoteUnavailable] when the PC doesn't answer (off, internet access turned off, no internet).
  Future<RemoteOffer> knock({Duration timeout = const Duration(seconds: 25)}) async {
    final http = HttpClient()..connectionTimeout = const Duration(seconds: 8);
    UdpPort? port;
    try {
      final id = _b64Url(_random(8));
      // UDP for hole punching: learn this socket's public address first (the PC punches to it).
      final cid = Random.secure().nextInt(0x7fffffff);
      final udp = <String>[];
      try {
        port = await UdpPort.bind();
        final mapped = await UdpLink.stun(port);
        if (mapped != null) udp.add('${mapped.$1.address}:${mapped.$2}');
        for (final ni in await NetworkInterface.list(type: InternetAddressType.IPv4)) {
          for (final a in ni.addresses) {
            if (!a.isLoopback && udp.length < 5) udp.add('${a.address}:${port.port}');
          }
        }
      } catch (_) {}
      final body = seal({
        't': 'knock',
        'id': id,
        'ts': DateTime.now().millisecondsSinceEpoch ~/ 1000,
        if (udp.isNotEmpty) 'udp': udp,
        if (udp.isNotEmpty) 'cid': cid,
      });
      final req = await http.postUrl(Uri.parse('$meetingPoint/$topic'));
      req.write(body);
      final resp = await req.close().timeout(const Duration(seconds: 10));
      final posted = jsonDecode(await resp.transform(utf8.decoder).join()) as Map<String, dynamic>;
      final since = posted['id'] as String? ?? '30s';

      // Poll for the answer (live streams get held back by some networks; polling always works).
      final end = DateTime.now().add(timeout);
      while (DateTime.now().isBefore(end)) {
        await Future<void>.delayed(const Duration(milliseconds: 900));
        final r = await http.getUrl(Uri.parse('$meetingPoint/$topic/json?poll=1&since=$since'));
        final text = await (await r.close().timeout(const Duration(seconds: 8))).transform(utf8.decoder).join();
        for (final line in const LineSplitter().convert(text)) {
          if (line.isEmpty) continue;
          final evt = jsonDecode(line) as Map<String, dynamic>;
          if (evt['event'] != 'message') continue;
          final m = open(evt['message'] as String? ?? '');
          if (m != null && m['t'] == 'offer' && m['re'] == id) {
            final pcUdp = <(InternetAddress, int)>[];
            for (final s in (m['udp'] as List? ?? const []).cast<String>()) {
              final i = s.lastIndexOf(':');
              final ip = i > 0 ? InternetAddress.tryParse(s.substring(0, i)) : null;
              final p = i > 0 ? int.tryParse(s.substring(i + 1)) : null;
              if (ip != null && p != null) pcUdp.add((ip, p));
            }
            final offer = RemoteOffer(
              ws: (m['addrs'] as List? ?? const []).cast<String>(),
              udp: m['cid'] == cid ? pcUdp : const [],
              port: m['cid'] == cid ? port : null,
              connId: cid,
              punchTag: UdpLink.punchTag(_derive('pcremote-auth'), cid),
            );
            if (offer.port == null) port?.close();
            port = null; // handed over
            return offer;
          }
        }
      }
      throw RemoteUnavailable();
    } on RemoteUnavailable {
      rethrow;
    } catch (e) {
      throw RemoteUnavailable(offline: true);
    } finally {
      http.close(force: true);
      port?.close();
    }
  }

  static Uint8List _random(int n) {
    final r = Random.secure();
    return Uint8List.fromList(List.generate(n, (_) => r.nextInt(256)));
  }

  static String _b64Url(Uint8List b) => base64Url.encode(b).replaceAll('=', '');
  static Uint8List _fromB64Url(String s) => base64Url.decode(s.padRight(s.length + (4 - s.length % 4) % 4, '='));
}

/// The PC's answer to a knock.
class RemoteOffer {
  RemoteOffer({required this.ws, required this.udp, required this.port, required this.connId, required this.punchTag});

  /// WebSocket addresses (router port, IPv6, local network).
  final List<String> ws;

  /// The PC's UDP addresses for hole punching (empty if the PC didn't open one).
  final List<(InternetAddress, int)> udp;

  /// This phone's UDP socket the PC punches to (close it if not used).
  final UdpPort? port;
  final int connId;
  final Uint8List punchTag;
}

class RemoteUnavailable implements Exception {
  RemoteUnavailable({this.offline = false});

  /// The meeting point itself couldn't be reached (no internet on the phone, or it's blocked).
  final bool offline;

  @override
  String toString() => offline
      ? "Couldn't reach the internet meeting point (ntfy.sh). Check the phone's internet connection."
      : "The PC didn't answer over the internet. Check that it's on, PC Remote is running, and "
          '"Allow access over the internet" is on.';
}
