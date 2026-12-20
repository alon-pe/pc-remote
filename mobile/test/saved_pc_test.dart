import 'dart:io';

import 'package:flutter_test/flutter_test.dart';
import 'package:pc_remote/links.dart';
import 'package:pc_remote/models.dart';
import 'package:pc_remote/transport.dart';

// 1.3.1: a saved PC connects fast even when it remembers old addresses, keeps only the newest ones, and links
// sent through chat apps carry a "how to use" text the apps can still read the link from.
void main() {
  test('a fresh QR code / link puts its addresses first, in order, and keeps only the newest 4', () {
    final pc = PcEntry(id: 'a', name: 'A', hosts: ['10.0.0.5', '10.0.0.6', '172.20.1.2', '192.168.1.9']);
    pc.mergeFrom(PcEntry(id: 'a', name: 'A', hosts: ['192.168.50.20', '10.212.1.1']));
    expect(pc.hosts, ['192.168.50.20', '10.212.1.1', '10.0.0.5', '10.0.0.6']);
  });

  test('the address that worked goes first; the list stays at 4', () {
    final pc = PcEntry(id: 'a', name: 'A', hosts: ['1.1.1.1', '2.2.2.2', '3.3.3.3', '4.4.4.4']);
    pc.rememberHost('3.3.3.3');
    expect(pc.hosts, ['3.3.3.3', '1.1.1.1', '2.2.2.2', '4.4.4.4']);
    pc.rememberHost('5.5.5.5');
    expect(pc.hosts, ['5.5.5.5', '3.3.3.3', '1.1.1.1', '2.2.2.2']);
  });

  test('saved PCs with a long list of old addresses load only the newest 4', () {
    final pc = PcEntry.fromJson({'id': 'a', 'name': 'A', 'hosts': ['1.1.1.1', '2.2.2.2', '3.3.3.3', '4.4.4.4', '5.5.5.5', '6.6.6.6']});
    expect(pc.hosts.length, 4);
    expect(pc.hosts.first, '1.1.1.1');
  });

  test('all saved addresses are tried at once: a dead old address does not hold up the working one', () async {
    final server = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
    server.listen((req) async {
      if (WebSocketTransformer.isUpgradeRequest(req)) await WebSocketTransformer.upgrade(req);
    });
    final watch = Stopwatch()..start();
    // 10.255.255.1 doesn't answer (an old network's address); listed first.
    final t = await WsTransport.connect(['10.255.255.1', '127.0.0.1'], server.port);
    expect(t.host, '127.0.0.1');
    expect(watch.elapsedMilliseconds, lessThan(2000));
    await t.close();
    await server.close(force: true);
  });

  test('a shared link message says how to use it, and the app still finds the link in it', () {
    const link = 'pcremote://connect?n=LAPTOP&id=abc&via=wifi&h=192.168.1.5&p=47800';
    final msg = Links.withHowTo(link, 'LAPTOP');
    expect(msg, contains('open PC Remote'));
    expect(Links.findIn(msg), link);
    expect(Links.withHowTo(msg, 'LAPTOP'), msg); // not added twice
    expect(Links.withHowTo('just some text', 'LAPTOP'), 'just some text');
  });

  test('1.3.2: shared links write addresses without dots (chat apps would make them web links) and read both forms', () {
    expect(Links.packAddress('172.28.0.209'), 'ac1c00d1');
    expect(Links.unpackAddress('ac1c00d1'), '172.28.0.209');
    expect(Links.unpackAddress('192.168.1.5'), '192.168.1.5'); // older links
    expect(Links.packAddress('fe80::1'), 'fe80::1');
    final pc = PcEntry(id: 'abc', name: 'LAPTOP', hosts: ['172.28.0.209', '10.0.0.2'], fingerprint: 'f');
    final link = Links.shareLinkFor(pc)!;
    expect(link, isNot(contains('172.28')));
    expect(RegExp(r'\d+\.\d+\.\d+\.\d+').hasMatch(link), isFalse);
    expect(PcEntry.fromQr(link)!.hosts, ['172.28.0.209', '10.0.0.2']);
    expect(PcEntry.fromQr('pcremote://connect?n=A&id=1&via=wifi&h=192.168.1.5,ac1c00d1&p=47800')!.hosts, ['192.168.1.5', '172.28.0.209']);
  });
}
