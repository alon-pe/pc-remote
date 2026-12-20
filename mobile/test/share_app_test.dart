import 'dart:io';

import 'package:flutter_test/flutter_test.dart';
import 'package:pc_remote/screens/share_app_screen.dart';
import 'package:qr/qr.dart';

void main() {
  test('serves the APK at its name only, and counts downloads', () async {
    final dir = await Directory.systemTemp.createTemp('apk');
    final f = File('${dir.path}/base.apk')..writeAsBytesSync(List.generate(100000, (i) => i % 251));
    final s = ApkServer(f, version: '1.6.5');
    var n = 0;
    s.onDownload = () => n++;
    await s.start(bindTo: InternetAddress.loopbackIPv4);
    final url = s.urlFor('127.0.0.1');
    expect(url, endsWith('/PcRemote-1.6.5.apk'));
    final http = HttpClient();
    final r = await (await http.getUrl(Uri.parse(url))).close();
    expect(r.statusCode, 200);
    expect(r.headers.contentType?.mimeType, 'application/vnd.android.package-archive');
    expect((await r.fold<List<int>>([], (a, b) => a..addAll(b))).length, 100000);
    final other = await (await http.getUrl(Uri.parse('http://127.0.0.1:${s.port}/data/secret'))).close();
    expect(other.statusCode, 404);
    await other.drain<void>();
    await Future<void>.delayed(const Duration(milliseconds: 50));
    expect(n, 1);
    http.close();
    await s.close();
    await dir.delete(recursive: true);
  });

  test('the QR code holds the download address', () {
    final code = QrCode.fromData(data: 'http://192.168.1.20:41234/PcRemote-1.6.5.apk', errorCorrectLevel: QrErrorCorrectLevel.M);
    expect(QrImage(code).moduleCount, greaterThan(20));
  });
}
