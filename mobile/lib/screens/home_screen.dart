import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import '../discovery.dart';
import '../files.dart';
import '../links.dart';
import '../models.dart';
import '../remote_link.dart';
import '../storage.dart';
import '../update_check.dart';
import '../widgets/shared_text.dart';
import 'connect_flow.dart';
import 'enter_code_screen.dart';
import 'scan_screen.dart';
import 'settings_screen.dart';
import 'share_app_screen.dart';
import 'watch_screen.dart';

class HomeScreen extends StatefulWidget {
  const HomeScreen({super.key});

  @override
  State<HomeScreen> createState() => _HomeScreenState();
}

class _HomeScreenState extends State<HomeScreen> with WidgetsBindingObserver {
  final _discovery = Discovery();
  Timer? _inviteTimer;
  int _inviteSince = DateTime.now().millisecondsSinceEpoch ~/ 1000 - 120; // invites from the last 2 minutes count
  bool _inviteShown = false;

  @override
  void initState() {
    super.initState();
    _discovery.start();
    WidgetsBinding.instance.addObserver(this);
    // A PC Remote link (shared by WhatsApp, SMS, mail…) opened the app, or arrives while it runs.
    // Another app's Share menu › PC Remote: kept until it's sent to a PC (the open one, or the one picked next).
    Links.listen(_openLink, onShared: (v) {
      final s = SharedItems.fromMap(v);
      if (s != null) SharedItems.pending.value = s;
    });
    Links.initialShare().then((v) {
      final s = SharedItems.fromMap(v);
      if (s != null) SharedItems.pending.value = s;
    });
    Links.initial().then((l) {
      if (l != null) {
        _openedByLink = true;
        _openLink(l);
      }
    });
    _startInvites();
    _offerCopiedLink();
    PhoneUpdate.instance.check();
  }

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    _inviteTimer?.cancel();
    _discovery.dispose();
    super.dispose();
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    if (state == AppLifecycleState.resumed) {
      _startInvites();
      _offerCopiedLink();
      PhoneUpdate.instance.check();
    } else if (state == AppLifecycleState.paused) {
      _inviteTimer?.cancel();
      _inviteTimer = null;
    }
  }

  bool _openedByLink = false, _offering = false;
  static const _device = MethodChannel('pcremote/device');

  /// A PC Remote link was just copied (WhatsApp, mail… don't make pcremote:// links tappable): opening the app
  /// offers to connect with it. Once per copy, and only for a copy from the last 10 minutes.
  Future<void> _offerCopiedLink() async {
    if (_offering) return;
    _offering = true;
    try {
      await Future.delayed(const Duration(milliseconds: 500)); // Android lets the app read the clipboard once it's in front
      if (!mounted || _openedByLink || !(ModalRoute.of(context)?.isCurrent ?? false)) return;
      final stamp = await _device.invokeMethod<int>('clipStamp');
      if (stamp == null || stamp == Store.instance.lastClipOffered) return;
      final now = DateTime.now().millisecondsSinceEpoch;
      Store.instance.lastClipOffered = stamp;
      if (stamp != 0 && now - stamp > 10 * 60 * 1000) return;
      final text = (await Clipboard.getData(Clipboard.kTextPlain))?.text ?? '';
      final link = Links.findIn(text);
      final pc = link == null ? null : PcEntry.fromQr(link);
      if (link == null || pc == null || !mounted) return;
      final known = Store.instance.savedPcs.where((e) => e.id == pc.id).firstOrNull;
      final go = await showDialog<bool>(
        context: context,
        builder: (ctx) => AlertDialog(
          icon: const Icon(Icons.link),
          title: Text('Connect to ${known?.name ?? pc.name}?'),
          content: const Text('You copied a PC Remote link.'),
          actions: [
            TextButton(onPressed: () => Navigator.pop(ctx, false), child: const Text('Not now')),
            FilledButton(onPressed: () => Navigator.pop(ctx, true), child: const Text('Connect')),
          ],
        ),
      );
      if (go == true && mounted) await _openLink(link);
    } catch (_) {
      // no clipboard access: the Paste a link button still works
    } finally {
      _offering = false;
      _openedByLink = false;
    }
  }

  Future<void> _openLink(String raw) async {
    final pc = PcEntry.fromQr(raw);
    if (pc == null || !mounted) return;
    Navigator.of(context).popUntil((r) => r.isFirst);
    final share = Uri.tryParse(raw)?.queryParameters['share'] == '1';
    // Another phone's Watch a phone code: share this screen with it (it's never saved as a PC).
    if (pc.isPeerPhone) {
      if (share) await connectTo(context, pc, share: true);
      return;
    }
    final known = Store.instance.savedPcs.where((e) => e.id == pc.id).firstOrNull;
    if (known != null) await Store.instance.savePc(known..mergeFrom(pc)); // keep its new addresses / internet key
    if (!mounted) return;
    // A View phone code: the PC wants to see this phone's screen.
    await connectTo(context, known ?? pc, bluetooth: !share && PcEntry.qrWantsBluetooth(raw), share: share);
  }

  // ---- invites: a PC (Control a PC › Who connected › Invite) asks this phone to connect. Checked every 15 s
  // while this screen is open, for the PCs that allow access from anywhere.
  void _startInvites() {
    _inviteTimer ??= Timer.periodic(const Duration(seconds: 15), (_) => _checkInvites());
    _checkInvites();
  }

  bool get _canGetMessages => Store.instance.savedPcs.any((p) => p.remoteKey != null);

  /// Looks for invites and links the PCs left for this phone since [_inviteSince] (or since [from]) and shows the
  /// ones not shown before, one after another. Returns how many were shown (null if it didn't look).
  Future<int?> _checkInvites({int? from}) async {
    if (!mounted || _inviteShown || !(ModalRoute.of(context)?.isCurrent ?? false)) return null;
    _inviteShown = true;
    final since = from ?? _inviteSince;
    _inviteSince = DateTime.now().millisecondsSinceEpoch ~/ 1000 - 5;
    var shown = 0;
    try {
      for (final pc in Store.instance.savedPcs.where((p) => p.remoteKey != null).toList()) {
        final list = await RemoteLink(pc.remoteKey!).invites(Store.instance.phoneId, since);
        for (final m in list) {
          final id = '${m['mid']}';
          if (m['id'] != pc.id || Store.instance.seenMessages.contains(id) || !mounted) continue;
          Store.instance.markSeen(id);
          shown++;
          if (m['t'] == 'share') {
            // "Send to my phone" on the PC: a link to copy or share from here.
            await showSharedText(context, from: pc.name, title: m['title'] as String? ?? '', text: m['text'] as String? ?? '');
            continue;
          }
          final go = await showDialog<bool>(
            context: context,
            builder: (ctx) => AlertDialog(
              icon: const Icon(Icons.connected_tv),
              title: Text('${pc.name} invites you'),
              content: Text('Someone at ${pc.name} asks this phone to connect and control it.'),
              actions: [
                TextButton(onPressed: () => Navigator.pop(ctx, false), child: const Text('Not now')),
                FilledButton(onPressed: () => Navigator.pop(ctx, true), child: const Text('Connect')),
              ],
            ),
          );
          if (go == true && mounted) {
            _inviteShown = false;
            await connectTo(context, pc);
            return shown;
          }
        }
      }
    } finally {
      _inviteShown = false;
    }
    return shown;
  }

  /// "Check for messages": everything the PCs left in the last 12 hours (as long as the meeting point keeps
  /// them) that this phone hasn't shown yet.
  Future<void> _checkNow() async {
    final messenger = ScaffoldMessenger.of(context);
    if (!_canGetMessages) {
      messenger.showSnackBar(const SnackBar(content: Text(
          'Messages come from PCs with Access from anywhere on. Turn it on in PC Remote on the PC, then connect once.')));
      return;
    }
    messenger.showSnackBar(const SnackBar(content: Text('Checking for messages from your PCs…'), duration: Duration(seconds: 2)));
    final n = await _checkInvites(from: DateTime.now().millisecondsSinceEpoch ~/ 1000 - 12 * 3600);
    if (!mounted) return;
    messenger.hideCurrentSnackBar();
    if (n == 0) messenger.showSnackBar(const SnackBar(content: Text('No new messages from your PCs.')));
  }

  /// A PC Remote link copied from anywhere (WhatsApp, mail, notes): connect, like scanning the code. The link is
  /// read here on the phone, so no web page is needed.
  Future<void> _pasteLink() async {
    final text = (await Clipboard.getData(Clipboard.kTextPlain))?.text ?? '';
    final link = Links.findIn(text);
    if (!mounted) return;
    if (link == null || PcEntry.fromQr(link) == null) {
      ScaffoldMessenger.of(context).showSnackBar(const SnackBar(
        content: Text('No PC Remote link on the clipboard. Copy the link first (in WhatsApp, mail…), then tap Paste.'),
      ));
      return;
    }
    await _openLink(link);
  }

  /// A 6-digit code from the PC (Home › Code): it answers with its Connect link; then it's like scanning the QR code.
  Future<void> _enterCode() async {
    final link = await Navigator.push<String>(context, MaterialPageRoute(builder: (_) => const EnterCodeScreen()));
    if (link != null && mounted) await _openLink(link);
  }

  Future<void> _scan() async {
    final scan = await Navigator.push<QrScan>(context, MaterialPageRoute(builder: (_) => const ScanScreen()));
    if (scan == null || !mounted) return;
    // Keep anything we already know (e.g. its Bluetooth address).
    final known = Store.instance.savedPcs.where((e) => e.id == scan.pc.id).firstOrNull;
    if (known != null) await Store.instance.savePc(known..mergeFrom(scan.pc)); // keep its new addresses / internet key
    if (!mounted) return;
    await connectTo(context, known ?? scan.pc, bluetooth: scan.bluetooth);
  }

  Future<void> _addManually() async {
    final host = TextEditingController();
    final port = TextEditingController(text: '${Proto.wsPort}');
    final ok = await showDialog<bool>(
      context: context,
      builder: (ctx) => AlertDialog(
        title: const Text('Connect by IP address'),
        content: Column(mainAxisSize: MainAxisSize.min, children: [
          TextField(
            controller: host,
            autofocus: true,
            keyboardType: TextInputType.url,
            decoration: const InputDecoration(labelText: 'PC address', hintText: '192.168.1.20'),
          ),
          TextField(controller: port, keyboardType: TextInputType.number, decoration: const InputDecoration(labelText: 'Port')),
          const SizedBox(height: 8),
          const Text('The address is shown in PC Remote on your PC, under the Connect code.', style: TextStyle(fontSize: 12)),
        ]),
        actions: [
          TextButton(onPressed: () => Navigator.pop(ctx, false), child: const Text('Cancel')),
          FilledButton(onPressed: () => Navigator.pop(ctx, true), child: const Text('Connect')),
        ],
      ),
    );
    if (ok != true || host.text.trim().isEmpty || !mounted) return;
    final h = host.text.trim().replaceAll(RegExp(r'^\w+://'), '').split(':').first;
    await connectTo(context, PcEntry(id: 'ip:$h', name: h, hosts: [h], port: int.tryParse(port.text) ?? Proto.wsPort));
  }

  /// More: the less used ways in (a sheet from the bottom).
  Future<void> _more() async {
    final pick = await showModalBottomSheet<String>(
      context: context,
      showDragHandle: true,
      builder: (ctx) => SafeArea(
        child: Column(mainAxisSize: MainAxisSize.min, children: [
          ListTile(
            leading: const Icon(Icons.content_paste_go),
            title: const Text('Paste a link'),
            subtitle: const Text('A PC Remote link from WhatsApp, SMS, mail…'),
            onTap: () => Navigator.pop(ctx, 'paste'),
          ),
          ListTile(
            leading: const Icon(Icons.share_outlined),
            title: const Text('Share the app'),
            subtitle: const Text('Put PC Remote on another phone'),
            onTap: () => Navigator.pop(ctx, 'share'),
          ),
          ListTile(
            leading: const Icon(Icons.edit_note),
            title: const Text('Connect by IP address'),
            onTap: () => Navigator.pop(ctx, 'ip'),
          ),
          const SizedBox(height: 8),
        ]),
      ),
    );
    if (!mounted) return;
    switch (pick) {
      case 'paste':
        await _pasteLink();
      case 'share':
        await Navigator.push(context, MaterialPageRoute(builder: (_) => const ShareAppScreen()));
      case 'ip':
        await _addManually();
    }
  }

  @override
  Widget build(BuildContext context) {
    return Scaffold(
      appBar: AppBar(
        title: const Text('PC Remote', style: TextStyle(fontWeight: FontWeight.bold)),
        actions: [
          IconButton(tooltip: 'Check for messages', icon: const Icon(Icons.mark_email_unread_outlined), onPressed: _checkNow),
          IconButton(tooltip: 'Search again', icon: const Icon(Icons.refresh), onPressed: _discovery.refresh),
          IconButton(
            tooltip: 'Settings',
            icon: const Icon(Icons.settings_outlined),
            onPressed: () => Navigator.push(context, MaterialPageRoute(builder: (_) => const SettingsScreen())),
          ),
        ],
      ),
      // The ways to connect, in a bar that never covers the list: Enter code (the main one), Watch a phone, Scan QR,
      // and More (Paste a link, Share the app, Connect by IP).
      bottomNavigationBar: _ActionBar(items: [
        _BarItem(Icons.pin_outlined, 'Enter code', _enterCode, main: true),
        _BarItem(Icons.mobile_screen_share_outlined, 'Watch',
            () => Navigator.push(context, MaterialPageRoute(builder: (_) => const WatchScreen()))),
        _BarItem(Icons.qr_code_scanner, 'Scan QR', _scan),
        _BarItem(Icons.more_horiz, 'More', _more),
      ]),
      body: ListenableBuilder(
        listenable: Listenable.merge([_discovery, Store.instance, SharedItems.pending, PhoneUpdate.instance]),
        builder: (context, _) {
          final saved = Store.instance.savedPcs;
          final savedIds = saved.map((e) => e.id).toSet();
          final wifi = _discovery.wifiPcs.where((e) => !savedIds.contains(e.id)).toList();
          final ble = _discovery.blePcs.where((e) => !saved.any((s) => s.bleId == e.bleId)).toList();

          // Freshen saved PCs with what discovery just saw (new IP after a DHCP change, etc).
          for (final s in saved) {
            final w = _discovery.wifiPcs.where((e) => e.id == s.id).firstOrNull;
            if (w != null) {
              for (final h in w.hosts.reversed) {
                if (s.hosts.isEmpty || s.hosts.first != h) s.rememberHost(h);
              }
              s.port = w.port;
            }
          }

          return RefreshIndicator(
            onRefresh: _discovery.refresh,
            child: ListView(
              padding: const EdgeInsets.fromLTRB(16, 8, 16, 24),
              children: [
                if (PhoneUpdate.instance.available != null) const UpdateCard(),
                if (SharedItems.pending.value != null)
                  Card(
                    color: Theme.of(context).colorScheme.primaryContainer,
                    margin: const EdgeInsets.only(top: 8),
                    child: ListTile(
                      leading: const Icon(Icons.send_to_mobile_outlined),
                      title: Text('Pick a PC to send ${SharedItems.pending.value!.describe} to'),
                      subtitle: const Text('Tap a PC below. You confirm before anything is sent.'),
                      trailing: IconButton(tooltip: 'Cancel', icon: const Icon(Icons.close), onPressed: () => SharedItems.pending.value = null),
                    ),
                  ),
                if (saved.isEmpty && wifi.isEmpty && ble.isEmpty) const _Empty(),
                if (saved.isNotEmpty) ...[
                  const _Header('My PCs'),
                  for (final pc in saved)
                    _PcTile(
                      pc: pc,
                      online: _discovery.wifiPcs.any((e) => e.id == pc.id),
                      onTap: () => connectTo(context, pc, onScan: _scan),
                      onBluetooth: (pc.bleId != null || pc.bluetooth) ? () => connectTo(context, pc, bluetooth: true) : null,
                      onForget: () => Store.instance.forgetPc(pc.id),
                      onShare: Links.shareLinkFor(pc) == null
                          ? null
                          : () => Links.share(
                                'Control ${pc.name} with PC Remote: copy this whole message, then open PC Remote on '
                                'your phone (it offers to connect), or tap the link if it opens.\n\n'
                                '${Links.shareLinkFor(pc)}\n\n'
                                'No PC Remote yet? Get it from ${pc.name} ("Get the app" in PC Remote).',
                                title: 'Share ${pc.name}',
                              ),
                    ),
                ],
                if (wifi.isNotEmpty) ...[
                  const _Header('On this Wi-Fi'),
                  for (final pc in wifi) _PcTile(pc: pc, online: true, onTap: () => connectTo(context, pc)),
                ],
                _Header('Nearby over Bluetooth', trailing: _discovery.bleScanning ? const SizedBox.square(dimension: 14, child: CircularProgressIndicator(strokeWidth: 2)) : null),
                if (_discovery.bleError != null)
                  Padding(padding: const EdgeInsets.symmetric(vertical: 8), child: Text(_discovery.bleError!, style: TextStyle(color: Theme.of(context).colorScheme.outline)))
                else if (ble.isEmpty)
                  Padding(
                    padding: const EdgeInsets.symmetric(vertical: 8),
                    child: Text(_discovery.bleScanning ? 'Looking…' : 'None found. Pull down to search again.',
                        style: TextStyle(color: Theme.of(context).colorScheme.outline)),
                  ),
                for (final pc in ble) _PcTile(pc: pc, online: true, onTap: () => connectTo(context, pc, bluetooth: true)),
              ],
            ),
          );
        },
      ),
    );
  }
}

class _Header extends StatelessWidget {
  const _Header(this.text, {this.trailing});
  final String text;
  final Widget? trailing;

  @override
  Widget build(BuildContext context) => Padding(
        padding: const EdgeInsets.only(top: 20, bottom: 8),
        child: Row(children: [
          Text(text, style: Theme.of(context).textTheme.titleSmall?.copyWith(color: Theme.of(context).colorScheme.primary)),
          if (trailing != null) ...[const SizedBox(width: 8), trailing!],
        ]),
      );
}

class _PcTile extends StatelessWidget {
  const _PcTile({required this.pc, required this.online, required this.onTap, this.onBluetooth, this.onForget, this.onShare});
  final PcEntry pc;
  final bool online;
  final VoidCallback onTap;
  final VoidCallback? onBluetooth;
  final VoidCallback? onForget;
  final VoidCallback? onShare;

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    final isBle = pc.id.startsWith('ble:');
    final internet = !online && !isBle && pc.remoteKey != null;
    // How this PC will be reached: on this Wi-Fi, Bluetooth, over the internet, or not right now.
    final (IconData icon, String how) = isBle
        ? (Icons.bluetooth, 'Bluetooth')
        : online
            ? (Icons.wifi, 'On this Wi-Fi')
            : internet
                ? (Icons.public, 'Over the internet')
                : (Icons.computer, pc.saved ? 'Not on this network' : '');
    final subtitle = [
      if (how.isNotEmpty) how,
      if (online && pc.hosts.isNotEmpty) pc.hosts.first,
      if (pc.hasPassword) 'Password',
    ].join('  ·  ');

    return Card(
      margin: const EdgeInsets.only(bottom: 8),
      child: ListTile(
        contentPadding: const EdgeInsets.fromLTRB(16, 6, 8, 6),
        leading: CircleAvatar(
          backgroundColor: scheme.primaryContainer,
          child: Icon(icon, color: scheme.onPrimaryContainer),
        ),
        title: Text(pc.name, style: const TextStyle(fontWeight: FontWeight.w600)),
        subtitle: subtitle.isEmpty ? null : Text(subtitle),
        onTap: onTap,
        trailing: (onBluetooth != null || onForget != null || onShare != null)
            ? PopupMenuButton<String>(
                onSelected: (v) => v == 'bt'
                    ? onBluetooth?.call()
                    : v == 'share'
                        ? onShare?.call()
                        : onForget?.call(),
                itemBuilder: (_) => [
                  if (onBluetooth != null) const PopupMenuItem(value: 'bt', child: Text('Connect over Bluetooth')),
                  if (onShare != null) const PopupMenuItem(value: 'share', child: Text('Share (WhatsApp, SMS…)')),
                  if (onForget != null) const PopupMenuItem(value: 'forget', child: Text('Forget this PC')),
                ],
              )
            : null,
      ),
    );
  }
}

class _Empty extends StatelessWidget {
  const _Empty();

  @override
  Widget build(BuildContext context) {
    final muted = Theme.of(context).colorScheme.outline;
    return Padding(
      padding: const EdgeInsets.symmetric(vertical: 48, horizontal: 8),
      child: Column(children: [
        Icon(Icons.devices, size: 64, color: muted),
        const SizedBox(height: 16),
        Text('No PCs yet', style: Theme.of(context).textTheme.titleLarge),
        const SizedBox(height: 8),
        Text(
          'Install PC Remote on your Windows PC, then tap Enter code below and type the code it shows (Home › Code), or tap Scan QR and point your camera at its "Connect to this PC" code.',
          textAlign: TextAlign.center,
          style: TextStyle(color: muted),
        ),
      ]),
    );
  }
}


class _BarItem {
  const _BarItem(this.icon, this.label, this.onTap, {this.main = false});
  final IconData icon;
  final String label;
  final VoidCallback onTap;
  final bool main;
}

/// A row of actions (not pages): each icon sits in the same size slot, so the labels line up; the main one is filled.
class _ActionBar extends StatelessWidget {
  const _ActionBar({required this.items});
  final List<_BarItem> items;

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    return Material(
      color: scheme.surfaceContainer,
      child: SafeArea(
        top: false,
        child: Padding(
          padding: const EdgeInsets.fromLTRB(4, 10, 4, 10),
          child: Row(children: [
            for (final it in items)
              Expanded(
                child: Semantics(
                  button: true,
                  label: it.label,
                  excludeSemantics: true,
                  child: InkWell(
                    borderRadius: BorderRadius.circular(16),
                    onTap: it.onTap,
                    child: Padding(
                      padding: const EdgeInsets.symmetric(vertical: 2),
                      child: Column(mainAxisSize: MainAxisSize.min, children: [
                        Container(
                          width: 60,
                          height: 32,
                          decoration: BoxDecoration(
                            color: it.main ? scheme.primaryContainer : Colors.transparent,
                            borderRadius: BorderRadius.circular(16),
                          ),
                          child: Icon(it.icon, color: it.main ? scheme.onPrimaryContainer : scheme.onSurfaceVariant),
                        ),
                        const SizedBox(height: 4),
                        Text(it.label,
                            maxLines: 1,
                            overflow: TextOverflow.ellipsis,
                            style: TextStyle(
                              fontSize: 12,
                              fontWeight: it.main ? FontWeight.w600 : FontWeight.w500,
                              color: it.main ? scheme.onSurface : scheme.onSurfaceVariant,
                            )),
                      ]),
                    ),
                  ),
                ),
              ),
          ]),
        ),
      ),
    );
  }
}

/// "Update available" at the top of the main page and in Settings (update_check.dart). While it downloads, the
/// button shows a spinner and the percent, and the line under it the megabytes so far; then "Opening the installer".
class UpdateCard extends StatelessWidget {
  const UpdateCard({super.key});

  static String _mb(int bytes) => (bytes / (1024 * 1024)).toStringAsFixed(1);

  @override
  Widget build(BuildContext context) {
    final u = PhoneUpdate.instance;
    final scheme = Theme.of(context).colorScheme;
    final busy = u.busy;
    final percent = u.progress;
    final String? status = u.downloading
        ? (u.total != null ? 'Downloading ${_mb(u.received)} of ${_mb(u.total!)} MB…' : 'Downloading ${_mb(u.received)} MB…')
        : u.installing
            ? 'Opening the installer…'
            : null;
    return Card(
      color: scheme.primaryContainer,
      margin: const EdgeInsets.only(top: 8),
      child: Padding(
        padding: const EdgeInsets.fromLTRB(16, 12, 12, 12),
        child: Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
          Row(children: [
            const Icon(Icons.system_update_outlined),
            const SizedBox(width: 12),
            Expanded(
              child: Text('PC Remote ${u.available} is available${u.current.isEmpty ? '' : ' (you have ${u.current})'}',
                  style: const TextStyle(fontWeight: FontWeight.w600)),
            ),
            FilledButton(
              onPressed: busy ? null : u.install,
              // Keeps its colour while busy, so the spinner and percent are easy to see.
              style: FilledButton.styleFrom(disabledBackgroundColor: scheme.primary, disabledForegroundColor: scheme.onPrimary),
              child: busy
                  ? Row(mainAxisSize: MainAxisSize.min, children: [
                      SizedBox(
                        width: 16,
                        height: 16,
                        child: CircularProgressIndicator(strokeWidth: 2, value: percent, color: scheme.onPrimary,
                            backgroundColor: percent == null ? null : scheme.onPrimary.withValues(alpha: 0.3)),
                      ),
                      const SizedBox(width: 8),
                      Text(u.installing ? 'Opening' : percent != null ? '${(percent * 100).floor()}%' : '${_mb(u.received)} MB'),
                    ])
                  : Text(u.error != null ? 'Try again' : 'Update'),
            ),
          ]),
          if (busy) ...[
            const SizedBox(height: 10),
            LinearProgressIndicator(value: u.installing ? null : percent),
            const SizedBox(height: 6),
            Text(status!, style: const TextStyle(fontSize: 13)),
          ],
          if (u.error != null && !busy) ...[
            const SizedBox(height: 8),
            Text(u.error!, style: const TextStyle(fontSize: 13)),
          ],
        ]),
      ),
    );
  }
}
