import 'dart:convert';

import 'links.dart';

/// Must match the PC app (Services/BleServer.cs and AppSettings.cs).
class Proto {
  static const wsPort = 47800;
  static const discoveryPort = 47801;
  static const discoveryRequest = 'PCREMOTE_DISCOVER';
  static const bleService = '7f1c0001-5b1e-4c6a-9d3e-2a6f9c1e0000';
  static const bleRx = '7f1c0002-5b1e-4c6a-9d3e-2a6f9c1e0000';
  static const bleTx = '7f1c0003-5b1e-4c6a-9d3e-2a6f9c1e0000';
  static const bleInfo = '7f1c0004-5b1e-4c6a-9d3e-2a6f9c1e0000';
  static const bleFrames = '7f1c0005-5b1e-4c6a-9d3e-2a6f9c1e0000';
}

/// A PC the phone knows about: found on Wi-Fi, found over Bluetooth, scanned from a QR code, or saved.
class PcEntry {
  PcEntry({
    required this.id,
    required this.name,
    List<String>? hosts,
    this.port = Proto.wsPort,
    this.token,
    this.fingerprint,
    this.passwordKey,
    this.bleId,
    this.remoteKey,
    this.hasPassword = false,
    this.bluetooth = false,
    this.saved = false,
  }) : hosts = hosts ?? [];

  /// The PC's device id, or `ble:<remoteId>` for a Bluetooth result we haven't connected to yet.
  String id;
  String name;
  List<String> hosts;
  int port;

  /// Another phone (Watch a phone), not a PC: only for sharing this phone's screen with it, never saved.
  bool get isPeerPhone => id.startsWith('ph-');

  /// Pairing token from the connect QR code (lets us skip the password).
  String? token;

  /// SHA-256 of the PC's identity key (from the QR code's fp=, or pinned on first connect).
  String? fingerprint;

  /// sha256("$id:$password") hex, remembered after a successful login.
  String? passwordKey;
  String? bleId;

  /// Internet link key from the connect QR code (rk=), when the PC allows access over the internet.
  String? remoteKey;
  bool hasPassword;
  bool bluetooth;
  bool saved;

  bool get hasWifi => hosts.isNotEmpty;

  /// Addresses kept per PC: the newest ones (an old network's address only slows connecting down).
  static const maxHosts = 4;

  /// [host] worked or was just seen: it goes first.
  void rememberHost(String host) {
    hosts
      ..remove(host)
      ..insert(0, host);
    if (hosts.length > maxHosts) hosts.removeRange(maxHosts, hosts.length);
  }
  bool get hasBle => bleId != null;

  void mergeFrom(PcEntry o) {
    if (o.name.isNotEmpty) name = o.name;
    // The new addresses (a fresh QR code / link) first, in their order, then older ones while there's room.
    if (o.hosts.isNotEmpty) {
      final merged = [...o.hosts, ...hosts.where((h) => !o.hosts.contains(h))];
      hosts
        ..clear()
        ..addAll(merged.take(maxHosts));
    }
    port = o.port;
    token = o.token ?? token;
    fingerprint = o.fingerprint ?? fingerprint;
    passwordKey = o.passwordKey ?? passwordKey;
    bleId = o.bleId ?? bleId;
    remoteKey = o.remoteKey ?? remoteKey;
    hasPassword = o.hasPassword;
    bluetooth = bluetooth || o.bluetooth;
  }

  Map<String, dynamic> toJson() => {
        'id': id,
        'name': name,
        'hosts': hosts,
        'port': port,
        'token': token,
        'fingerprint': fingerprint,
        'passwordKey': passwordKey,
        'bleId': bleId,
        'remoteKey': remoteKey,
        'hasPassword': hasPassword,
        'bluetooth': bluetooth,
      };

  factory PcEntry.fromJson(Map<String, dynamic> j) => PcEntry(
        id: j['id'] as String,
        name: j['name'] as String? ?? 'PC',
        hosts: ((j['hosts'] as List?)?.cast<String>() ?? []).take(maxHosts).toList(),
        port: j['port'] as int? ?? Proto.wsPort,
        token: j['token'] as String?,
        fingerprint: j['fingerprint'] as String?,
        passwordKey: j['passwordKey'] as String?,
        bleId: j['bleId'] as String?,
        remoteKey: j['remoteKey'] as String?,
        hasPassword: j['hasPassword'] as bool? ?? false,
        bluetooth: j['bluetooth'] as bool? ?? false,
        saved: true,
      );

  /// Parses the PC app's connect QR code. There's one per transport:
  ///   Wi-Fi:     `pcremote://connect?n=<name>&id=<id>&tk=<token>&via=wifi&h=<ip1,ip2>&p=<port>`
  ///              (in links sent through chat apps the addresses are 8 hex digits, see [Links.packAddress])
  ///   Bluetooth: `pcremote://connect?n=<name>&id=<id>&tk=<token>&via=bt`
  /// Use [qrWantsBluetooth] to tell which one was scanned.
  /// Also takes an invite link (`pcremote://join?n=&id=&fp=&rk=`: over the internet) and the web form of both
  /// (see [Links]).
  static PcEntry? fromQr(String raw) {
    final link = Links.normalize(raw);
    final uri = link == null ? null : Uri.tryParse(link);
    if (uri == null || uri.scheme != 'pcremote' || (uri.host != 'connect' && uri.host != 'join')) return null;
    final q = uri.queryParameters;
    final id = q['id'];
    if (id == null || id.isEmpty) return null;
    return PcEntry(
      id: id,
      name: q['n'] ?? 'PC',
      hosts: (q['h'] ?? '').split(',').where((s) => s.isNotEmpty).map(Links.unpackAddress).toList(),
      port: int.tryParse(q['p'] ?? '') ?? Proto.wsPort,
      token: q['tk'],
      fingerprint: q['fp'],
      remoteKey: q['rk'],
      bluetooth: q['via'] == 'bt' || q['bt'] == '1',
    );
  }

  static bool qrWantsBluetooth(String raw) => Uri.tryParse(Links.normalize(raw) ?? '')?.queryParameters['via'] == 'bt';

  static String encodeList(List<PcEntry> list) => jsonEncode(list.map((e) => e.toJson()).toList());
  static List<PcEntry> decodeList(String s) =>
      (jsonDecode(s) as List).map((e) => PcEntry.fromJson(e as Map<String, dynamic>)).toList();
}

class MonitorInfo {
  MonitorInfo(this.index, this.width, this.height, this.primary, {this.device = '', this.isPhone = false});
  final int index, width, height;
  final bool primary;

  /// Windows device name, e.g. \\.\DISPLAY2 — stable while the monitor stays connected.
  final String device;

  /// A virtual monitor that some phone (maybe this one) is using as an extra screen.
  final bool isPhone;
}
