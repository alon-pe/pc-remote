import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';

import 'package:flutter_test/flutter_test.dart';
import 'package:pc_remote/connect_code.dart';
import 'package:pc_remote/models.dart';
import 'package:pc_remote/secure_channel.dart';
import 'package:pointycastle/export.dart';

/// Seals like the PC does (Services/Remote/ConnectCode.cs SealBox), for the round trip below.
String _sealLikePc(Uint8List key, String json) {
  final nonce = Uint8List.fromList(List.generate(12, (i) => i + 1));
  final gcm = GCMBlockCipher(AESEngine())
    ..init(true, AEADParameters(KeyParameter(key), 128, nonce, Uint8List.fromList(utf8.encode('pcremote-code-v1'))));
  return base64Url.encode([...nonce, ...gcm.process(Uint8List.fromList(utf8.encode(json)))]).replaceAll('=', '');
}

// 1.3.6: connecting with a 6-digit code shown on the PC (Home › Code).
void main() {
  test('codes: 6 digits, spaces and dashes ignored', () {
    expect(ConnectCode.clean('482 915'), '482915');
    expect(ConnectCode.clean('482-915'), '482915');
    expect(ConnectCode.clean('48291'), isNull);
    expect(ConnectCode.clean('4829150'), isNull);
  });

  test('topic matches the PC (sha256 of "pcremote-code|<code>", 40 hex digits)', () {
    expect(ConnectCode.topicFor('482915'), startsWith('pcc'));
    expect(ConnectCode.topicFor('482915').length, 43);
    expect(ConnectCode.topicFor('482915'), isNot(ConnectCode.topicFor('482916')));
  });

  test("the PC's answer opens with both keys and the code, and not with another code", () {
    final phone = EphemeralKey.generate(), pc = EphemeralKey.generate();
    final pcKey = ConnectCode.boxKey(pc.agree(phone.publicRaw), phone.publicRaw, pc.publicRaw, '482915');
    final box = _sealLikePc(pcKey, jsonEncode({'link': 'pcremote://connect?n=PC&id=1'}));
    final phoneKey = ConnectCode.boxKey(phone.agree(pc.publicRaw), phone.publicRaw, pc.publicRaw, '482915');
    expect(ConnectCode.openBox(phoneKey, box), 'pcremote://connect?n=PC&id=1');
    final wrong = ConnectCode.boxKey(phone.agree(pc.publicRaw), phone.publicRaw, pc.publicRaw, '482916');
    expect(ConnectCode.openBox(wrong, box), isNull);
  });

  // Against a real PC Remote showing code 482915 (tests/pc/code.mjs has the switches):
  //   PCREMOTE_E2E_CODE=482915 flutter test test/connect_code_test.dart
  final code = Platform.environment['PCREMOTE_E2E_CODE'];
  test('end to end: the PC answers the code with its Connect link, once', () async {
    final link = await ConnectCode.join(code!, deviceName: 'flutter-test');
    final pc = PcEntry.fromQr(link);
    expect(pc, isNotNull);
    expect(pc!.hosts, isNotEmpty);
    expect(pc.fingerprint, hasLength(64));
    await expectLater(ConnectCode.join(code, deviceName: 'flutter-test', timeout: const Duration(seconds: 8)),
        throwsA(isA<CodeNotAnswered>()));
  }, skip: code == null ? 'set PCREMOTE_E2E_CODE' : null, timeout: const Timeout(Duration(seconds: 60)));
}
