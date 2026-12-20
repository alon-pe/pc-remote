import 'dart:async';
import 'dart:convert';

import 'package:flutter/foundation.dart';
import 'package:flutter/services.dart';

import 'connection.dart';
import 'storage.dart';

/// A file chosen in Android's picker or shared from another app (a content:// address on the phone).
class PhoneFile {
  const PhoneFile({required this.uri, required this.name, required this.size, this.mime});
  final String uri, name;
  final int size; // -1 = unknown
  final String? mime;

  static PhoneFile fromMap(Map m) => PhoneFile(
        uri: m['uri'] as String,
        name: (m['name'] as String?) ?? 'file',
        size: (m['size'] as num?)?.toInt() ?? -1,
        mime: m['mime'] as String?,
      );
}

/// What another app shared to PC Remote (its Share menu): files and/or a link or text. Waits here until it's
/// sent to a PC (the PC open now, or the one picked next).
class SharedItems {
  const SharedItems({this.text, this.files = const []});
  final String? text;
  final List<PhoneFile> files;

  static SharedItems? fromMap(Object? v) {
    if (v is! Map) return null;
    final files = ((v['files'] as List?) ?? const []).whereType<Map>().map(PhoneFile.fromMap).toList();
    final text = (v['text'] as String?)?.trim();
    if (files.isEmpty && (text == null || text.isEmpty)) return null;
    return SharedItems(text: text == null || text.isEmpty ? null : text, files: files);
  }

  /// "3 photos", "report.pdf", "a link"…
  String get describe {
    if (files.isEmpty) return isLink ? 'a link' : 'some text';
    if (files.length == 1) return files.first.name;
    return '${files.length} files';
  }

  bool get isLink => text != null && (text!.startsWith('http://') || text!.startsWith('https://')) && !text!.contains(' ');

  static final pending = ValueNotifier<SharedItems?>(null);
}

/// The Android side (channel "pcremote/files", Files.kt).
class PhoneFiles {
  static const _ch = MethodChannel('pcremote/files');

  static Future<List<PhoneFile>> pick() async {
    final r = await _ch.invokeMethod<List>('pick');
    return (r ?? const []).whereType<Map>().map(PhoneFile.fromMap).toList();
  }

  static Future<int> open(String uri) async => (await _ch.invokeMethod<int>('open', {'uri': uri}))!;
  static Future<Uint8List?> read(int id, int max) => _ch.invokeMethod<Uint8List>('read', {'id': id, 'max': max});
  static Future<void> close(int id) => _ch.invokeMethod('close', {'id': id});
  static Future<int> create(String name, String mime) async => (await _ch.invokeMethod<int>('create', {'name': name, 'mime': mime}))!;
  static Future<void> write(int id, Uint8List data) => _ch.invokeMethod('write', {'id': id, 'data': data});
  static Future<Map> finish(int id) async => (await _ch.invokeMethod<Map>('finish', {'id': id}))!;
  static Future<void> abort(int id) => _ch.invokeMethod('abort', {'id': id});
  static Future<bool> view(String uri, String? mime) async => (await _ch.invokeMethod<bool>('view', {'uri': uri, 'mime': mime})) ?? false;

  static String mimeFor(String name) {
    final ext = name.contains('.') ? name.split('.').last.toLowerCase() : '';
    return const {
          'jpg': 'image/jpeg', 'jpeg': 'image/jpeg', 'png': 'image/png', 'gif': 'image/gif', 'webp': 'image/webp', 'heic': 'image/heic',
          'mp4': 'video/mp4', 'mov': 'video/quicktime', 'mp3': 'audio/mpeg', 'm4a': 'audio/mp4', 'wav': 'audio/wav',
          'pdf': 'application/pdf', 'txt': 'text/plain', 'csv': 'text/csv', 'html': 'text/html', 'zip': 'application/zip',
          'doc': 'application/msword', 'docx': 'application/vnd.openxmlformats-officedocument.wordprocessingml.document',
          'xls': 'application/vnd.ms-excel', 'xlsx': 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet',
          'ppt': 'application/vnd.ms-powerpoint', 'pptx': 'application/vnd.openxmlformats-officedocument.presentationml.presentation',
          'apk': 'application/vnd.android.package-archive',
        }[ext] ??
        'application/octet-stream';
  }
}

/// Sends files to the PC (docs/PROTOCOL.md, "Files and clipboard"): "file", base64 "fchunk"s with at most 8
/// waiting for "fack", "fend"; the PC answers "fdone". One file at a time. Same as PC to PC.
class FileSend {
  FileSend(this.conn, {this.read = PhoneFiles.read, this.open = PhoneFiles.open, this.close = PhoneFiles.close});
  final PcConnection conn;
  final Future<Uint8List?> Function(int id, int max) read;
  final Future<int> Function(String uri) open;
  final Future<void> Function(int id) close;

  static const chunk = 48 * 1024, window = 8;
  static int _nextId = 1;

  /// Null when the PC saved it, else why not.
  Future<String?> send(PhoneFile f, {void Function(int percent)? progress}) async {
    final id = _nextId++;
    var credits = window;
    Completer<void>? room;
    final started = Completer<bool>();
    final done = Completer<Map<String, dynamic>>();
    final sub = conn.messages.where((m) => (m['t'] == 'fack' || m['t'] == 'fdone') && (m['id'] as num?)?.toInt() == id).listen((m) {
      if (m['t'] == 'fdone') {
        if (!done.isCompleted) done.complete(m);
        if (!started.isCompleted) started.complete(false);
        room?.complete();
        room = null;
      } else if (((m['seq'] as num?) ?? 0) < 0) {
        if (!started.isCompleted) started.complete(true);
      } else {
        credits++;
        room?.complete();
        room = null;
      }
    });
    int? handle;
    try {
      handle = await open(f.uri);
      // Unknown size (some apps don't say): read it all first.
      List<Uint8List>? whole;
      var size = f.size;
      if (size < 0) {
        whole = [];
        size = 0;
        for (Uint8List? b; (b = await read(handle, chunk)) != null;) {
          whole.add(b!);
          size += b.length;
          if (size > 512 * 1024 * 1024) return 'That file is too big to send without knowing its size.';
        }
      }
      await conn.transport.send({'t': 'file', 'id': id, 'name': f.name, 'size': size});
      // Up to 100 s: the first time, the PC asks its person whether to accept files from this phone.
      if (!await started.future.timeout(const Duration(seconds: 100), onTimeout: () => false)) {
        if (done.isCompleted) return (await done.future)['reason'] as String? ?? 'Refused on the PC.';
        return "The PC didn't answer.";
      }
      var sent = 0, seq = 0, part = 0;
      while (true) {
        final b = whole != null ? (part < whole.length ? whole[part++] : null) : await read(handle, chunk);
        if (b == null) break;
        while (credits == 0) {
          if (done.isCompleted) return (await done.future)['reason'] as String? ?? 'Stopped on the PC.';
          room = Completer<void>();
          await room!.future.timeout(const Duration(seconds: 30), onTimeout: () => throw TimeoutException('The PC stopped answering.'));
        }
        credits--;
        await conn.transport.send({'t': 'fchunk', 'id': id, 'seq': seq++, 'data': base64Encode(b)});
        sent += b.length;
        progress?.call(size == 0 ? 100 : (sent * 100 ~/ size));
      }
      await conn.transport.send({'t': 'fend', 'id': id});
      final d = await done.future.timeout(const Duration(seconds: 30));
      return d['ok'] == true ? null : (d['reason'] as String? ?? 'The PC didn\'t save it.');
    } on TimeoutException catch (e) {
      return e.message ?? "The PC stopped answering.";
    } catch (e) {
      return '$e';
    } finally {
      await sub.cancel();
      if (handle != null) {
        try {
          await close(handle);
        } catch (_) {}
      }
    }
  }
}

/// Files the PC sends to this phone (PC Remote › Connected › send icon): asks the first time for each PC,
/// then saves them in Downloads/PcRemote.
class FileReceive {
  FileReceive(this.conn, {required this.ask, required this.onSaved, this.onFailed});
  final PcConnection conn;

  /// First file from this PC: may it send files? (name, size)
  final Future<bool> Function(String name, int size) ask;
  final void Function(String name, String uri, String mime) onSaved;
  final void Function(String name, String why)? onFailed;

  final _in = <int, _Incoming>{};
  Future<void> _queue = Future.value();
  StreamSubscription? _sub;

  void start() {
    _sub = conn.messages
        .where((m) => m['t'] == 'file' || m['t'] == 'fchunk' || m['t'] == 'fend')
        // In order: each message waits for the one before (writes are asynchronous).
        .listen((m) => _queue = _queue.then((_) => _on(m)).catchError((_) {}));
  }

  Future<void> stop() async {
    await _sub?.cancel();
    for (final f in _in.values) {
      try {
        await PhoneFiles.abort(f.handle);
      } catch (_) {}
    }
    _in.clear();
  }

  Future<void> _on(Map<String, dynamic> m) async {
    final id = (m['id'] as num?)?.toInt() ?? 0;
    switch (m['t']) {
      case 'file':
        final name = _safe(m['name'] as String? ?? 'file');
        final size = (m['size'] as num?)?.toInt() ?? 0;
        var ok = Store.instance.filesFromPcs.contains(conn.pc.id);
        if (!ok) {
          ok = await ask(name, size);
          if (ok) Store.instance.allowFilesFrom(conn.pc.id);
        }
        if (!ok) {
          await conn.transport.send({'t': 'fdone', 'id': id, 'ok': false, 'reason': 'Not accepted on the phone.'});
          return;
        }
        try {
          final mime = PhoneFiles.mimeFor(name);
          final h = await PhoneFiles.create(name, mime);
          _in[id] = _Incoming(h, name, mime, size);
          await conn.transport.send({'t': 'fack', 'id': id, 'seq': -1});
        } catch (e) {
          await conn.transport.send({'t': 'fdone', 'id': id, 'ok': false, 'reason': "The phone couldn't save it: $e"});
        }
      case 'fchunk':
        final f = _in[id];
        final seq = (m['seq'] as num?)?.toInt() ?? -1;
        if (f == null || seq != f.next) return;
        final data = base64Decode(m['data'] as String? ?? '');
        if (f.received + data.length > f.size) {
          _in.remove(id);
          await PhoneFiles.abort(f.handle);
          await conn.transport.send({'t': 'fdone', 'id': id, 'ok': false, 'reason': 'The file grew while it was being sent.'});
          return;
        }
        await PhoneFiles.write(f.handle, data);
        f.received += data.length;
        f.next++;
        await conn.transport.send({'t': 'fack', 'id': id, 'seq': seq});
      case 'fend':
        final f = _in.remove(id);
        if (f == null) return;
        if (f.received != f.size) {
          await PhoneFiles.abort(f.handle);
          await conn.transport.send({'t': 'fdone', 'id': id, 'ok': false, 'reason': 'The file arrived incomplete.'});
          onFailed?.call(f.name, 'it arrived incomplete');
          return;
        }
        final r = await PhoneFiles.finish(f.handle);
        await conn.transport.send({'t': 'fdone', 'id': id, 'ok': true});
        onSaved(r['name'] as String? ?? f.name, r['uri'] as String, f.mime);
    }
  }

  static String _safe(String name) {
    var n = name.replaceAll('\\', '/').split('/').last.replaceAll(RegExp(r'[<>:"|?*\x00-\x1F]'), '_').trim();
    if (n.isEmpty || n == '.' || n == '..') n = 'file';
    return n.length > 120 ? n.substring(0, 120) : n;
  }
}

class _Incoming {
  _Incoming(this.handle, this.name, this.mime, this.size);
  final int handle;
  final String name, mime;
  final int size;
  int received = 0, next = 0;
}

extension PcConnectionFiles on PcConnection {
  /// A link or text shared from this phone: onto the PC's clipboard (PC Remote 1.2.12+).
  Future<void> sendText(String text) => transport.send({'t': 'text', 'text': text});
}
