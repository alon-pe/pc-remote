import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:flutter/foundation.dart';
import 'package:flutter_blue_plus/flutter_blue_plus.dart';

import 'models.dart';

/// Finds PCs running PC Remote: UDP broadcast on Wi-Fi, and a service-UUID scan on Bluetooth LE.
class Discovery extends ChangeNotifier {
  final Map<String, PcEntry> _wifi = {};
  final Map<String, PcEntry> _ble = {};
  RawDatagramSocket? _socket;
  Timer? _pinger;
  StreamSubscription? _scanSub;
  bool bleScanning = false;
  String? bleError;

  List<PcEntry> get wifiPcs => _wifi.values.toList();
  List<PcEntry> get blePcs => _ble.values.toList();

  Future<void> start() async {
    await _startWifi();
    await startBle();
  }

  // --------------------------------------------------------------- Wi-Fi

  Future<void> _startWifi() async {
    try {
      _socket = await RawDatagramSocket.bind(InternetAddress.anyIPv4, 0);
      _socket!.broadcastEnabled = true;
      _socket!.listen((event) {
        if (event != RawSocketEvent.read) return;
        final d = _socket?.receive();
        if (d == null) return;
        try {
          final j = jsonDecode(utf8.decode(d.data)) as Map<String, dynamic>;
          if (j['t'] != 'pc') return;
          final id = j['id'] as String;
          final host = d.address.address;
          final e = _wifi[id] ??= PcEntry(id: id, name: j['name'] as String? ?? 'PC');
          e.name = j['name'] as String? ?? e.name;
          e.port = j['port'] as int? ?? Proto.wsPort;
          e.hasPassword = j['pw'] == true;
          if (e.hosts.isEmpty || e.hosts.first != host) e.rememberHost(host);
          notifyListeners();
        } catch (_) {}
      });
      _ping();
      _pinger = Timer.periodic(const Duration(seconds: 3), (_) => _ping());
    } catch (e) {
      debugPrint('LAN discovery unavailable: $e');
    }
  }

  void _ping() {
    final s = _socket;
    if (s == null) return;
    final data = utf8.encode(Proto.discoveryRequest);
    try {
      s.send(data, InternetAddress('255.255.255.255'), Proto.discoveryPort);
    } catch (_) {}
  }

  // ----------------------------------------------------------- Bluetooth

  Future<void> startBle() async {
    try {
      if (!await FlutterBluePlus.isSupported) {
        bleError = 'Bluetooth is not available on this device';
        notifyListeners();
        return;
      }
      if (FlutterBluePlus.adapterStateNow != BluetoothAdapterState.on) {
        // On iOS the state is "unknown" for a moment after launch.
        final state = await FlutterBluePlus.adapterState
            .where((s) => s != BluetoothAdapterState.unknown)
            .first
            .timeout(const Duration(seconds: 3), onTimeout: () => BluetoothAdapterState.unknown);
        if (state != BluetoothAdapterState.on) {
          bleError = 'Turn on Bluetooth to find PCs nearby';
          notifyListeners();
          return;
        }
      }
      bleError = null;
      _scanSub ??= FlutterBluePlus.onScanResults.listen((results) {
        for (final r in results) {
          final id = r.device.remoteId.str;
          final name = r.advertisementData.advName.isNotEmpty
              ? r.advertisementData.advName
              : (r.device.platformName.isNotEmpty ? r.device.platformName : 'PC (Bluetooth)');
          final e = _ble['ble:$id'] ??= PcEntry(id: 'ble:$id', name: name, bleId: id, bluetooth: true);
          e.name = name;
        }
        notifyListeners();
      });
      bleScanning = true;
      notifyListeners();
      await FlutterBluePlus.startScan(
        withServices: [Guid(Proto.bleService)],
        timeout: const Duration(seconds: 15),
      );
      await FlutterBluePlus.isScanning.where((s) => !s).first;
    } catch (e) {
      bleError = 'Bluetooth scan failed: $e';
    }
    bleScanning = false;
    notifyListeners();
  }

  Future<void> refresh() async {
    _wifi.clear();
    _ble.clear();
    notifyListeners();
    _ping();
    await startBle();
  }

  @override
  void dispose() {
    _pinger?.cancel();
    _socket?.close();
    _scanSub?.cancel();
    FlutterBluePlus.stopScan();
    super.dispose();
  }
}
