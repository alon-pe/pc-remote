import 'dart:async';
import 'dart:io';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:qr/qr.dart';

import '../peer_watch.dart' show PeerHost;

/// Share the app: gives another phone this phone's own installed copy of PC Remote.
///   - QR code (same Wi-Fi): the other phone scans it with its camera and downloads the app from this phone, like
///     the PC's Get the app. [ApkServer] serves only the APK, only while this page is open.
///   - Send the file: Android's share sheet (Quick Share works nearby without Wi-Fi; WhatsApp, mail…).
class ShareAppScreen extends StatefulWidget {
  const ShareAppScreen({super.key});

  @override
  State<ShareAppScreen> createState() => _ShareAppScreenState();
}

class _ShareAppScreenState extends State<ShareAppScreen> {
  static const _ch = MethodChannel('pcremote/app');
  ApkServer? _server;
  String? _url, _problem, _version;
  int _downloads = 0;

  @override
  void initState() {
    super.initState();
    _start();
  }

  Future<void> _start() async {
    try {
      final apk = await _ch.invokeMapMethod<String, dynamic>('apk');
      final path = apk?['path'] as String?;
      _version = apk?['version'] as String?;
      if (path == null) throw const FileSystemException('no APK');
      final addresses = await PeerHost.localAddresses();
      if (addresses.isEmpty) {
        setState(() => _problem = 'Connect to Wi-Fi to show a QR code. Or send the file below.');
        return;
      }
      final s = _server = ApkServer(File(path), version: _version ?? '')..onDownload = () => setState(() => _downloads++);
      await s.start();
      if (!mounted) {
        await s.close();
        return;
      }
      setState(() => _url = s.urlFor(addresses.first));
    } catch (e) {
      if (mounted) setState(() => _problem = "Couldn't start the QR download: $e. Send the file below instead.");
    }
  }

  @override
  void dispose() {
    _server?.close();
    super.dispose();
  }

  Future<void> _send() async {
    try {
      await _ch.invokeMethod('send');
    } catch (e) {
      if (mounted) ScaffoldMessenger.of(context).showSnackBar(SnackBar(content: Text("Couldn't open sharing: $e")));
    }
  }

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    return Scaffold(
      appBar: AppBar(title: const Text('Share the app')),
      body: ListView(padding: const EdgeInsets.fromLTRB(24, 8, 24, 32), children: [
        Text('Scan with the other phone\'s camera', textAlign: TextAlign.center, style: Theme.of(context).textTheme.titleMedium),
        const SizedBox(height: 16),
        Center(
          child: Container(
            width: 240,
            height: 240,
            padding: const EdgeInsets.all(14),
            decoration: BoxDecoration(color: Colors.white, borderRadius: BorderRadius.circular(16)),
            child: _url != null
                ? CustomPaint(painter: QrPainter(_url!))
                : _problem == null
                    ? const Center(child: CircularProgressIndicator())
                    : Center(child: Icon(Icons.wifi_off, size: 48, color: Colors.grey.shade600)),
          ),
        ),
        const SizedBox(height: 14),
        Text(
          _problem ??
              'Both phones on the same Wi-Fi. It downloads PC Remote${_version != null ? ' $_version' : ''} from this phone; '
                  'keep this page open until it finishes. Then open the file to install (allow installing from the browser if asked).',
          textAlign: TextAlign.center,
          style: TextStyle(color: _problem != null ? scheme.error : scheme.outline),
        ),
        if (_downloads > 0) ...[
          const SizedBox(height: 10),
          Text(_downloads == 1 ? 'Downloaded once.' : 'Downloaded $_downloads times.',
              textAlign: TextAlign.center, style: TextStyle(color: scheme.primary)),
        ],
        const SizedBox(height: 28),
        const Divider(),
        const SizedBox(height: 16),
        FilledButton.tonalIcon(onPressed: _send, icon: const Icon(Icons.share), label: const Text('Send the file')),
        const SizedBox(height: 8),
        Text('Quick Share works nearby without Wi-Fi; or WhatsApp, mail and so on.',
            textAlign: TextAlign.center, style: TextStyle(fontSize: 12, color: scheme.outline)),
      ]),
    );
  }
}

/// Serves this app's APK on the local network: `GET /PcRemote-(version).apk` and nothing else.
class ApkServer {
  ApkServer(this.apk, {this.version = ''});
  final File apk;
  final String version;
  HttpServer? _server;
  void Function()? onDownload;

  String get fileName => 'PcRemote${version.isEmpty ? '' : '-$version'}.apk';

  Future<void> start({InternetAddress? bindTo}) async {
    final s = _server = await HttpServer.bind(bindTo ?? InternetAddress.anyIPv4, 0);
    s.listen((req) async {
      final res = req.response;
      try {
        if (req.method != 'GET' || req.uri.path != '/$fileName') {
          res.statusCode = HttpStatus.notFound;
          return;
        }
        res.headers
          ..contentType = ContentType('application', 'vnd.android.package-archive')
          ..set('Content-Disposition', 'attachment; filename="$fileName"');
        res.contentLength = await apk.length();
        await res.addStream(apk.openRead());
        onDownload?.call();
      } catch (_) {
      } finally {
        try {
          await res.close();
        } catch (_) {}
      }
    }, onError: (_) {});
  }

  int get port => _server?.port ?? 0;

  String urlFor(String host) => 'http://$host:$port/$fileName';

  Future<void> close() async => _server?.close(force: true);
}

/// Draws [data] as a QR code (black on the white box around it).
class QrPainter extends CustomPainter {
  QrPainter(this.data) : _image = QrImage(QrCode.fromData(data: data, errorCorrectLevel: QrErrorCorrectLevel.M));
  final String data;
  final QrImage _image;

  @override
  void paint(Canvas canvas, Size size) {
    final n = _image.moduleCount;
    final cell = size.shortestSide / n;
    final paint = Paint()..color = Colors.black;
    for (var y = 0; y < n; y++) {
      for (var x = 0; x < n; x++) {
        if (_image.isDark(y, x)) canvas.drawRect(Rect.fromLTWH(x * cell, y * cell, cell + 0.5, cell + 0.5), paint);
      }
    }
  }

  @override
  bool shouldRepaint(QrPainter old) => old.data != data;
}
