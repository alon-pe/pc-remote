import 'package:flutter_test/flutter_test.dart';
import 'package:pc_remote/models.dart';
import 'package:pc_remote/remote_link.dart';
import 'package:pc_remote/transport.dart';

// Same link key as tests/pc/internet.mjs; expected values computed there with Node's crypto (= the PC's .NET code).
const testKey = 'q8Gm1rH0b3kq0iJm8w2yX1g9pTqf5sQ3nV7cL2eA0dU';

void main() {
  final link = RemoteLink(testKey);

  test('topic and auth proof match the PC', () {
    expect(link.topic, 'pcref628017226bde130ea118550d936aa7b4cb6951');
    expect(link.proof('abc123'), 'b4d52abbb1b3e681613aa7529d5416159ee8d4b2fdb9308b93c7390eb13ef045');
  });

  test('opens an offer sealed by the PC side', () {
    final m = link.open('BwcHBwcHBwcHBwcH88pRVLgKY2LdsKgT-CUu2h49KeHRXK6iXnoz1u7exPmoEv1hpCz03q9GuFzx8mDiQerG03UgKxn946P4DAfY2uHfzGQ');
    expect(m, {'t': 'offer', 're': 'x', 'addrs': ['ws://1.2.3.4:5/ws']});
  });

  test('seal/open round trip; other keys and tampering are rejected', () {
    final sealed = link.seal({'t': 'knock', 'id': 'k1', 'ts': 1});
    expect(link.open(sealed), {'t': 'knock', 'id': 'k1', 'ts': 1});
    expect(RemoteLink('AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA').open(sealed), isNull);
    final tampered = '${sealed.substring(0, 20)}${sealed[20] == 'A' ? 'B' : 'A'}${sealed.substring(21)}';
    expect(link.open(tampered), isNull);
  });

  test('connect QR code carries the link key', () {
    final pc = PcEntry.fromQr('pcremote://connect?n=Home&id=abc&tk=t&fp=f&rk=$testKey&via=wifi&h=192.168.1.5&p=47800')!;
    expect(pc.remoteKey, testKey);
    expect(PcEntry.fromJson(pc.toJson()).remoteKey, testKey);
  });

  test('local vs internet addresses', () {
    for (final h in ['192.168.1.5', '10.0.0.2', '172.20.1.1', 'fe80::1', 'fd12::5']) {
      expect(WsTransport.isLocalAddress(h), isTrue, reason: h);
    }
    for (final h in ['8.8.8.8', '2a02:6680::1', '100.70.1.2']) {
      expect(WsTransport.isLocalAddress(h), isFalse, reason: h);
    }
  });
}
