import 'dart:async';
import 'dart:typed_data';

import 'package:flutter_test/flutter_test.dart';
import 'package:pc_remote/connection.dart';
import 'package:pc_remote/models.dart';
import 'package:pc_remote/secure_channel.dart';
import 'package:pc_remote/storage.dart';
import 'package:pc_remote/transport.dart';
import 'package:shared_preferences/shared_preferences.dart';

/// A Bluetooth-like link whose send buffer the test fills and empties.
class SlowLink implements Transport, BusyTransport {
  @override
  bool busy = false;
  @override
  SecureChannel? secure;
  final sent = <Map<String, dynamic>>[];
  final _done = Completer<void>();
  @override
  String get label => 'Bluetooth';
  @override
  bool get supportsScreen => true;
  @override
  Stream<Map<String, dynamic>> get messages => const Stream.empty();
  @override
  Stream<Uint8List> get frames => const Stream.empty();
  @override
  Future<void> get done => _done.future;
  @override
  Future<void> send(Map<String, dynamic> msg) async => sent.add(msg);
  @override
  Future<void> close() async {
    if (!_done.isCompleted) _done.complete();
  }
}

// 1.3.5: over Bluetooth in full-screen view, fast mouse moves filled the phone's send buffer and the app dropped
// the link. While the link is busy, moves now add up and go as one message once it catches up.
void main() {
  setUpAll(() async {
    SharedPreferences.setMockInitialValues({});
    await Store.init();
  });

  PcConnection make(SlowLink link) => PcConnection.forTest(PcEntry(id: 'pc', name: 'PC'), link);

  test('while the link is busy, moves add up instead of queueing; they go as one when it catches up', () {
    final link = SlowLink();
    final c = make(link);
    link.busy = true;
    for (var i = 0; i < 10; i++) {
      c.move(3, -2);
      c.flushNow();
    }
    expect(link.sent, isEmpty);
    link.busy = false;
    c.flushNow();
    expect(link.sent, [
      {'t': 'm', 'dx': 30.0, 'dy': -20.0},
    ]);
  });

  test('a click while busy still moves the pointer into place first', () {
    final link = SlowLink();
    final c = make(link);
    link.busy = true;
    c.move(12, 7);
    c.flushNow();
    c.mouseButton('l');
    expect(link.sent.map((m) => m['t']), ['m', 'b']);
    expect(link.sent.first['dx'], 12.0);
  });

  test('scrolling adds up the same way', () {
    final link = SlowLink();
    final c = make(link);
    link.busy = true;
    c.scroll(0, 120);
    c.flushNow();
    c.scroll(0, 120);
    c.flushNow();
    expect(link.sent, isEmpty);
    link.busy = false;
    c.flushNow();
    expect(link.sent, [
      {'t': 'w', 'dx': 0, 'dy': 240},
    ]);
  });
}
