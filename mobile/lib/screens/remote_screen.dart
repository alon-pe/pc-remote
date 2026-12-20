import 'dart:async';

import 'package:flutter/foundation.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:wakelock_plus/wakelock_plus.dart';

import '../files.dart';
import '../connection.dart';
import '../storage.dart';
import '../widgets/shared_text.dart';
import '../widgets/extra_screen.dart';
import '../widgets/keyboard_dock.dart';
import '../widgets/screen_view.dart';
import '../widgets/touchpad.dart';
import '../transport.dart';
import '../unlock.dart';
import '../video.dart';
import 'connect_flow.dart';

class RemoteScreen extends StatefulWidget {
  const RemoteScreen({super.key, required this.conn});
  final PcConnection conn;

  @override
  State<RemoteScreen> createState() => _RemoteScreenState();
}

class _RemoteScreenState extends State<RemoteScreen> with WidgetsBindingObserver {
  // Tabs: 0 = Touchpad (with the keyboard bar), 1 = Screen, 2 = Extra screen.
  int _tab = 0;
  final _keyboard = KeyboardController();
  bool _fullscreen = false;
  PcConnection get _c => widget.conn;
  StreamSubscription? _shareSub;

  // ---- files: from the PC (saved in Downloads/PcRemote) and to the PC (📤, or another app's Share menu)
  late final FileReceive _files = FileReceive(_c, ask: _askFiles, onSaved: _received,
      onFailed: (name, why) => _snack("$name wasn't received: $why"));

  void _snack(String text, {SnackBarAction? action}) {
    if (!mounted) return;
    ScaffoldMessenger.of(context).showSnackBar(SnackBar(content: Text(text), action: action, duration: const Duration(seconds: 5), persist: false));
  }

  static String _size(int b) => b >= 1 << 20 ? '${(b / (1 << 20)).toStringAsFixed(1)} MB' : '${(b / 1024).ceil()} KB';

  Future<bool> _askFiles(String name, int size) async {
    if (!mounted) return false;
    final ok = await showDialog<bool>(
      context: context,
      builder: (ctx) => AlertDialog(
        icon: const Icon(Icons.download),
        title: Text('Receive files from ${_c.pc.name}?'),
        content: Text('${_c.pc.name} wants to send you "$name" (${_size(size)}).\n\n'
            "Allow it to send files to this phone? They're saved in Downloads/PcRemote. You won't be asked again for ${_c.pc.name}."),
        actions: [
          TextButton(onPressed: () => Navigator.pop(ctx, false), child: const Text("Don't allow")),
          FilledButton(onPressed: () => Navigator.pop(ctx, true), child: const Text('Allow')),
        ],
      ),
    );
    return ok == true;
  }

  void _received(String name, String uri, String mime) =>
      _snack('Received $name (Downloads/PcRemote)', action: SnackBarAction(label: 'Open', onPressed: () => PhoneFiles.view(uri, mime)));

  /// Something was shared to PC Remote from another app while this PC is open: offer to send it here.
  void _onShared() {
    final items = SharedItems.pending.value;
    if (items == null || !mounted || !_c.connected || !(ModalRoute.of(context)?.isCurrent ?? false)) return;
    SharedItems.pending.value = null;
    _sendShared(items);
  }

  Future<void> _sendShared(SharedItems items) async {
    final go = await showDialog<bool>(
      context: context,
      builder: (ctx) => AlertDialog(
        icon: const Icon(Icons.send_to_mobile_outlined),
        title: Text('Send to ${_c.pc.name}?'),
        content: Text(items.files.isNotEmpty
            ? 'Send ${items.describe} to ${_c.pc.name}? Files are saved in Documents\\PcRemote on the PC.'
            : 'Send ${items.describe} to ${_c.pc.name}? It goes onto the PC\'s clipboard, ready to paste (Ctrl+V).'),
        actions: [
          TextButton(onPressed: () => Navigator.pop(ctx, false), child: const Text('Cancel')),
          FilledButton(onPressed: () => Navigator.pop(ctx, true), child: const Text('Send')),
        ],
      ),
    );
    if (go != true || !mounted) return;
    if (items.files.isNotEmpty) {
      await _sendFiles(items.files);
    } else if (items.text != null) {
      if (!_c.canSendText) return _snack('Update PC Remote on the PC to send links to it.');
      await _c.sendText(items.text!);
      _snack('Sent. On ${_c.pc.name} it\'s on the clipboard: press Ctrl+V to paste.');
    }
  }

  Future<void> _pickAndSend() async {
    if (!_c.canSendFiles) return _snack('Update PC Remote on the PC to send files to it.');
    final list = await PhoneFiles.pick();
    if (list.isNotEmpty && mounted) await _sendFiles(list);
  }

  Future<void> _sendFiles(List<PhoneFile> files) async {
    if (!_c.canSendFiles) return _snack('Update PC Remote on the PC to send files to it.');
    if (_c.transport.label == 'Bluetooth') return _snack('Sending files needs Wi-Fi or the internet: Bluetooth is too slow for them.');
    final status = ValueNotifier<String>('Starting…');
    final percent = ValueNotifier<double?>(null);
    final nav = Navigator.of(context, rootNavigator: true);
    showDialog<void>(
      context: context,
      barrierDismissible: false,
      builder: (ctx) => AlertDialog(
        title: Text('Sending to ${_c.pc.name}'),
        content: Column(mainAxisSize: MainAxisSize.min, crossAxisAlignment: CrossAxisAlignment.start, children: [
          ValueListenableBuilder(valueListenable: status, builder: (_, s, __) => Text(s, maxLines: 2, overflow: TextOverflow.ellipsis)),
          const SizedBox(height: 12),
          ValueListenableBuilder(valueListenable: percent, builder: (_, p, __) => LinearProgressIndicator(value: p)),
        ]),
      ),
    );
    String? error;
    var sent = 0;
    for (final f in files) {
      status.value = files.length > 1 ? '${f.name}  (${sent + 1} of ${files.length})' : f.name;
      percent.value = 0;
      error = await FileSend(_c).send(f, progress: (p) => percent.value = p / 100);
      if (error != null) break;
      sent++;
    }
    nav.pop();
    if (error != null) {
      _snack("${files[sent].name} wasn't sent: $error");
    } else {
      _snack(sent == 1 ? 'Sent ${files.first.name} to ${_c.pc.name} (Documents\\PcRemote)' : 'Sent $sent files to ${_c.pc.name} (Documents\\PcRemote)');
    }
  }
  late final FingerprintUnlock _unlock = FingerprintUnlock(_c);

  /// Fingerprint unlock uses the Android Keystore; not available elsewhere yet.
  static bool get _unlockSupportedHere => defaultTargetPlatform == TargetPlatform.android;

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
    if (_unlockSupportedHere) _unlock.refresh();
    // "Send to my phone" on the PC while connected: show the link to copy or share.
    _files.start();
    SharedItems.pending.addListener(_onShared);
    WidgetsBinding.instance.addPostFrameCallback((_) => _onShared()); // shared just before connecting
    _shareSub = _c.messages.where((m) => m['t'] == 'share').listen((m) {
      if (!mounted) return;
      showSharedText(context, from: m['n'] as String? ?? _c.pc.name, title: m['title'] as String? ?? '', text: m['text'] as String? ?? '');
    });
    _c.addListener(_updateWakelock);
    _c.addListener(_autoReconnect);
    Store.instance.addListener(_updateWakelock);
    // After a reconnect, switch the extra screen back on if it was on (the PC kept it for 30 s).
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (!mounted) return;
      final (w, h) = ExtraScreenTab.extraPixels(context);
      _c.resumeExtraIfWanted(w, h);
      if (_c.extraState != ExtraState.off) setState(() => _tab = 2);
      _updateWakelock();
    });
  }

  /// Fullscreen PC picture: no app bars, the phone's status/navigation bars hidden, and on the Screen tab
  /// the phone turns sideways for a landscape PC monitor (like a video).
  void _setFullscreen(bool on) {
    _keyboard.hide(); // opens again only for a text box on the PC or the keyboard button
    setState(() => _fullscreen = on);
    if (on) {
      SystemChrome.setEnabledSystemUIMode(SystemUiMode.immersiveSticky);
      if (_tab == 1) SystemChrome.setPreferredOrientations([DeviceOrientation.landscapeLeft, DeviceOrientation.landscapeRight]);
      // Extra screen turned with "Turn 90°": hold the phone the same way as the PC screen.
      final want = Store.instance.extraLandscape;
      if (_tab == 2 && want != null) {
        SystemChrome.setPreferredOrientations(
            want ? [DeviceOrientation.landscapeLeft, DeviceOrientation.landscapeRight] : [DeviceOrientation.portraitUp]);
      }
    } else {
      SystemChrome.setEnabledSystemUIMode(SystemUiMode.edgeToEdge);
      SystemChrome.setPreferredOrientations([]);
    }
  }

  /// Extra screen in full screen: switch between upright and sideways by hand. Works even when the phone's
  /// auto-rotate is locked (then Android never says the phone was turned). The PC screen follows
  /// (ExtraScreenView checks its shape every second). Leaving full screen lets the phone rotate freely again.
  void _turnExtra() {
    ExtraScreenTab.turn(context, _c);
    SystemChrome.setPreferredOrientations(Store.instance.extraLandscape == true
        ? [DeviceOrientation.landscapeLeft, DeviceOrientation.landscapeRight]
        : [DeviceOrientation.portraitUp]);
  }

  bool? _wakelockOn;

  /// Keeps the phone screen awake while you're watching the PC screen (setting, on by default).
  void _updateWakelock() {
    final on = Store.instance.keepScreenOn && _c.connected && (_tab >= 1 || _c.extraState == ExtraState.on);
    if (on == _wakelockOn) return;
    _wakelockOn = on;
    WakelockPlus.toggle(enable: on);
  }

  // ---- leaving the app: closing it (swiping it away) says goodbye to the PC at once; in the background the
  // connection stays for a minute (to copy something from another app and come back), then it is closed.
  Timer? _backgroundTimer;

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    if (state == AppLifecycleState.resumed) {
      _backgroundTimer?.cancel();
      _backgroundTimer = null;
    } else if (state == AppLifecycleState.paused) {
      _backgroundTimer ??= Timer(const Duration(minutes: 1), () {
        _backgroundTimer = null;
        if (mounted) Navigator.of(context).popUntil((r) => r.isFirst); // back to the PC list: disconnects
      });
    } else if (state == AppLifecycleState.detached) {
      if (_c.connected) _c.disconnect();
    }
  }

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    _backgroundTimer?.cancel();
    _shareSub?.cancel();
    _files.stop();
    SharedItems.pending.removeListener(_onShared);
    if (_fullscreen) {
      SystemChrome.setEnabledSystemUIMode(SystemUiMode.edgeToEdge);
      SystemChrome.setPreferredOrientations([]);
    }
    _keyboard.dispose();
    _c.removeListener(_updateWakelock);
    _c.removeListener(_autoReconnect);
    Store.instance.removeListener(_updateWakelock);
    WakelockPlus.disable();
    // Leaving this PC on purpose ends the extra screen right away (its windows go back to the PC).
    // When just switching between Wi-Fi and Bluetooth, the PC keeps it and it comes back on the new link.
    if (_c.connected && _c.extraState != ExtraState.off && !_switching) _c.setExtra(false, 0, 0);
    if (_c.connected) _c.disconnect();
    _unlock.dispose();
    _c.dispose();
    super.dispose();
  }

  bool _switching = false;
  bool _autoReconnectTried = false;

  /// A Bluetooth link that dropped by itself (not kicked by the PC) reconnects once on its own.
  void _autoReconnect() {
    if (_c.connected || _autoReconnectTried || _c.kickedReason != null || !_onBluetooth || !mounted) return;
    _autoReconnectTried = true;
    Future<void>.delayed(const Duration(seconds: 1), () {
      if (mounted && !_c.connected) _reconnect();
    });
  }

  bool get _onBluetooth => _c.transport is BleTransport;
  bool get _canSwitch => _onBluetooth ? _c.pc.hosts.isNotEmpty : (_c.pc.bleId != null || _c.pc.bluetooth);

  /// Reconnects over the other link (network <-> Bluetooth). The PC sees the same phone, so it replaces
  /// the old connection and keeps the extra screen.
  Future<void> _switchLink() async {
    final pc = _c.pc;
    final toBluetooth = !_onBluetooth;
    final nav = Navigator.of(context);
    _switching = true;
    nav.pop();
    await Future<void>.delayed(const Duration(milliseconds: 300));
    if (nav.mounted) await connectTo(nav.context, pc, bluetooth: toBluetooth);
  }

  Future<void> _reconnect() async {
    final pc = _c.pc;
    final bt = _c.transport.label == 'Bluetooth';
    final nav = Navigator.of(context);
    nav.pop();
    await Future<void>.delayed(const Duration(milliseconds: 300));
    // This screen is gone now; run the connect flow from the navigator's own context.
    if (nav.mounted) await connectTo(nav.context, pc, bluetooth: bt);
  }

  @override
  Widget build(BuildContext context) {
    return ListenableBuilder(
      listenable: Listenable.merge([_c, _unlock]),
      builder: (context, _) {
        final scheme = Theme.of(context).colorScheme;
        if (_fullscreen && _tab >= 1) {
          return PopScope(
            canPop: false,
            onPopInvokedWithResult: (didPop, _) => _setFullscreen(false), // back = leave full screen
            child: Scaffold(
              backgroundColor: Colors.black,
              resizeToAvoidBottomInset: false, // the phone keyboard covers the picture instead of shrinking it
              body: ScreenKeyboard(
                conn: _c,
                controller: _keyboard,
                panel: true,
                child: _tab == 1
                    ? ScreenView(conn: _c, fullscreen: true, onFullscreen: _setFullscreen, onKeyboard: _keyboard.toggle)
                    : ExtraScreenTab(conn: _c, fullscreen: true, onFullscreen: _setFullscreen, onKeyboard: _keyboard.toggle, onTurn: _turnExtra),
              ),
            ),
          );
        }
        // On the picture tabs the keyboard floats, so the picture keeps its size.
        final floatKb = _tab >= 1 && Store.instance.floatingKeyboard;
        return Scaffold(
          resizeToAvoidBottomInset: !floatKb,
          appBar: AppBar(
            title: InkWell(
              onTap: () => _showConnectionDetails(context),
              child: Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
              Text(_c.pc.name),
              Text(
                !_c.connected
                    ? 'Disconnected'
                    : 'Connected over ${_c.transport.label}${_c.extraState == ExtraState.on ? '  ·  extra screen on' : ''}',
                style: TextStyle(fontSize: 12, color: _c.connected ? scheme.primary : scheme.error),
              ),
            ])),
            actions: [
              if (_tab != 0) // on the Touchpad tab it sits between the mouse buttons
              ListenableBuilder(
                listenable: _keyboard,
                builder: (_, __) => IconButton(
                  tooltip: _keyboard.shown ? 'Hide keyboard' : 'Keyboard',
                  isSelected: _keyboard.shown,
                  icon: const Icon(Icons.keyboard_outlined),
                  selectedIcon: const Icon(Icons.keyboard),
                  onPressed: _keyboard.toggle,
                ),
              ),
              if (_c.canSendFiles) IconButton(tooltip: 'Send files to the PC', icon: const Icon(Icons.upload_file), onPressed: _pickAndSend),
              IconButton(tooltip: 'Connection details', icon: const Icon(Icons.info_outline), onPressed: () => _showConnectionDetails(context)),
              IconButton(tooltip: 'Settings', icon: const Icon(Icons.tune), onPressed: () => _showSettings(context)),
              IconButton(
                tooltip: 'Disconnect',
                icon: const Icon(Icons.link_off),
                onPressed: () => Navigator.pop(context),
              ),
            ],
          ),
          body: SafeArea(
            child: Column(children: [
              if (_c.connected && _c.blockedBy != null)
                MaterialBanner(
                  leading: const Icon(Icons.admin_panel_settings_outlined),
                  content: Text(
                    '"${_c.blockedBy}" runs as administrator, so Windows ignores the phone while it\'s in front. '
                    'Close or switch away from it with the PC\'s own mouse, or click "Restart as administrator" in PC Remote on the PC.',
                  ),
                  actions: const [SizedBox.shrink()],
                ),
              // Only when this PC offers fingerprint unlock; if it's off there, the phone shows nothing about it.
              if (_c.connected && _c.locked && _unlockSupportedHere &&
                  _c.unlockStatus != UnlockStatus.unsupported && _c.unlockStatus != UnlockStatus.off)
                _lockedBanner(context),
              // Lock-screen control: the touchpad and keyboard drive the PIN prompt on the PC.
              if (_c.connected && _c.locked && _c.lockInput)
                MaterialBanner(
                  leading: const Icon(Icons.keyboard_alt_outlined),
                  content: const Text('Controlling the lock screen. Click the PIN box with the touchpad, then type your PIN with the keyboard.'),
                  actions: const [SizedBox.shrink()],
                ),
              if (_c.connected && _c.locked && !_c.lockInput)
                MaterialBanner(
                  leading: const Icon(Icons.lock_outline),
                  content: const Text('The PC is locked. Windows ignores the phone on the PIN screen unless '
                      '"Allow controlling the lock screen" is set up in PC Remote on the PC.'),
                  actions: const [SizedBox.shrink()],
                ),
              if (!_c.connected)
                MaterialBanner(
                  content: Text(_c.kickedReason ?? 'Lost connection to the PC.'),
                  actions: [TextButton(onPressed: _reconnect, child: const Text('Reconnect'))],
                ),
              Expanded(
                child: Padding(
                  padding: _tab >= 1 ? EdgeInsets.zero : const EdgeInsets.fromLTRB(12, 4, 12, 12),
                  child: AbsorbPointer(
                    absorbing: !_c.connected,
                    child: floatKb
                        ? ScreenKeyboard(
                            conn: _c,
                            controller: _keyboard,
                            child: _tab == 1
                                ? ScreenView(conn: _c, onFullscreen: _setFullscreen, onKeyboard: _keyboard.toggle)
                                : ExtraScreenTab(conn: _c, onFullscreen: _setFullscreen, onKeyboard: _keyboard.toggle),
                          )
                        : KeyboardDock(
                            conn: _c,
                            controller: _keyboard,
                            child: switch (_tab) {
                              0 => Touchpad(conn: _c, onKeyboard: _keyboard.toggle),
                              1 => ScreenView(conn: _c, onFullscreen: _setFullscreen, onKeyboard: _keyboard.toggle),
                              _ => ExtraScreenTab(conn: _c, onFullscreen: _setFullscreen, onKeyboard: _keyboard.toggle),
                            },
                          ),
                  ),
                ),
              ),
            ]),
          ),
          bottomNavigationBar: NavigationBar(
            selectedIndex: _tab,
            onDestinationSelected: (i) {
              if (i != _tab) _keyboard.hide();
              setState(() => _tab = i);
              _updateWakelock();
            },
            destinations: [
              const NavigationDestination(icon: Icon(Icons.touch_app_outlined), selectedIcon: Icon(Icons.touch_app), label: 'Touchpad'),
              const NavigationDestination(icon: Icon(Icons.desktop_windows_outlined), selectedIcon: Icon(Icons.desktop_windows), label: 'Screen'),
              NavigationDestination(
                // A dot on the tab while this phone is acting as a PC screen, even when another tab is open.
                icon: Badge(isLabelVisible: _c.extraState == ExtraState.on, child: const Icon(Icons.add_to_queue_outlined)),
                selectedIcon: const Icon(Icons.add_to_queue),
                label: 'Extra screen',
              ),
            ],
          ),
        );
      },
    );
  }

  // ------------------------------------------------------ fingerprint unlock

  Widget _lockedBanner(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    final String text;
    final List<Widget> actions;
    switch (_unlock.status) {
      case UnlockStatus.ready:
        text = switch (_unlock.step) {
          UnlockStep.challenge => 'Asking the PC...',
          UnlockStep.fingerprint => 'Touch the fingerprint sensor.',
          UnlockStep.unlocking => 'Unlocking...',
          UnlockStep.done => 'Unlocked.',
          _ => 'The PC is locked.',
        };
        actions = [
          FilledButton.icon(
            onPressed: _unlock.busy ? null : _runUnlock,
            icon: _unlock.busy
                ? const SizedBox(width: 18, height: 18, child: CircularProgressIndicator(strokeWidth: 2))
                : const Icon(Icons.fingerprint),
            label: const Text('Unlock PC'),
          ),
        ];
      case UnlockStatus.pending:
        text = 'The PC is locked. Fingerprint unlock is waiting for you to approve this phone in PC Remote on the PC.';
        actions = const [SizedBox.shrink()];
      case UnlockStatus.untrusted:
        text = 'The PC is locked. Set up fingerprint unlock to unlock it from this phone next time.';
        actions = [TextButton(onPressed: _setUpUnlock, child: const Text('Set up'))];
      case UnlockStatus.off || UnlockStatus.unsupported:
        text = 'The PC is locked. Fingerprint unlock is off in PC Remote on the PC.';
        actions = const [SizedBox.shrink()];
    }
    return MaterialBanner(
      backgroundColor: scheme.primaryContainer,
      leading: Icon(Icons.lock_outline, color: scheme.onPrimaryContainer),
      content: Text(text, style: TextStyle(color: scheme.onPrimaryContainer)),
      actions: actions,
    );
  }

  Future<void> _runUnlock() async {
    final messenger = ScaffoldMessenger.of(context);
    final ok = await _unlock.unlock();
    if (!mounted) return;
    if (ok) {
      messenger.showSnackBar(const SnackBar(content: Text('PC unlocked')));
    } else if (_unlock.message != null) {
      final again = _unlock.failure == UnlockFailure.keyInvalidated || _unlock.failure == UnlockFailure.notSetUp;
      messenger.showSnackBar(SnackBar(
        content: Text(_unlock.message!),
        duration: const Duration(seconds: 6),
        persist: false,
        action: again ? SnackBarAction(label: 'Set up', onPressed: _setUpUnlock) : null,
      ));
    }
    _unlock.reset();
  }

  Future<void> _setUpUnlock() async {
    final messenger = ScaffoldMessenger.of(context);
    String text;
    try {
      final s = await _unlock.setUp();
      text = s == UnlockStatus.ready
          ? 'Fingerprint unlock is on.'
          : 'Almost done: in PC Remote on the PC, tick this phone under "Fingerprint unlock".';
    } on UnlockException catch (e) {
      text = e.message;
    } on TimeoutException {
      text = "The PC didn't answer. Try again.";
    } catch (e) {
      text = "Couldn't set up fingerprint unlock: $e";
    }
    if (mounted) messenger.showSnackBar(SnackBar(content: Text(text), duration: const Duration(seconds: 6)));
  }

  Future<void> _removeUnlock() async {
    final messenger = ScaffoldMessenger.of(context);
    var text = 'Fingerprint unlock removed.';
    try {
      await _unlock.remove();
    } on UnlockException catch (e) {
      text = e.message;
    } catch (e) {
      text = "Couldn't remove fingerprint unlock: $e";
    }
    if (mounted) messenger.showSnackBar(SnackBar(content: Text(text)));
  }

  static String _unlockLabel(UnlockStatus s) => switch (s) {
        UnlockStatus.unsupported => 'Needs a newer PC Remote on the PC',
        UnlockStatus.off => 'Off on the PC',
        UnlockStatus.untrusted => 'Not set up',
        UnlockStatus.pending => 'Waiting for you to approve this phone on the PC',
        UnlockStatus.ready => 'On',
      };

  /// The fingerprint unlock button for the Connection sheet (null when there's nothing to offer).
  Widget? _unlockButton(BuildContext sheetContext) {
    if (!_c.connected || !_unlockSupportedHere) return null;
    void run(Future<void> Function() f) {
      Navigator.pop(sheetContext);
      f();
    }

    return switch (_unlock.status) {
      UnlockStatus.untrusted => FilledButton.tonalIcon(
          onPressed: () => run(_setUpUnlock),
          icon: const Icon(Icons.fingerprint),
          label: const Text('Set up fingerprint unlock'),
        ),
      UnlockStatus.pending || UnlockStatus.ready => OutlinedButton.icon(
          onPressed: () => run(_removeUnlock),
          icon: const Icon(Icons.no_encryption_outlined),
          label: const Text('Remove fingerprint unlock'),
        ),
      _ => null,
    };
  }

  /// Settings, grouped by what they affect.
  void _showSettings(BuildContext context) {
    Widget section(BuildContext ctx, String title) => Padding(
          padding: const EdgeInsets.only(top: 18, bottom: 6),
          child: Text(title.toUpperCase(),
              style: TextStyle(fontSize: 12, letterSpacing: .8, fontWeight: FontWeight.w700, color: Theme.of(ctx).colorScheme.primary)),
        );
    Widget label(BuildContext ctx, String text) => Text(text, style: Theme.of(ctx).textTheme.titleSmall);
    Widget note(BuildContext ctx, String text) =>
        Text(text, style: TextStyle(fontSize: 12, color: Theme.of(ctx).colorScheme.outline));

    showModalBottomSheet(
      context: context,
      showDragHandle: true,
      isScrollControlled: true,
      builder: (_) => ListenableBuilder(
        listenable: Store.instance,
        builder: (context, _) {
          final s = Store.instance;
          return SafeArea(
            child: SizedBox(
              height: MediaQuery.of(context).size.height * 0.8,
              child: ListView(padding: const EdgeInsets.fromLTRB(20, 0, 20, 24), children: [
                Text('Settings', style: Theme.of(context).textTheme.titleLarge),

                section(context, 'Touchpad and mouse'),
                label(context, 'Pointer speed'),
                Slider(value: s.sensitivity, min: 0.4, max: 4, onChanged: (v) => s.sensitivity = v),
                label(context, 'Scroll speed'),
                Slider(value: s.scrollSpeed, min: 0.2, max: 4, onChanged: (v) => s.scrollSpeed = v),
                SwitchListTile(
                  contentPadding: EdgeInsets.zero,
                  title: const Text('Natural scrolling'),
                  subtitle: const Text('Content follows your fingers, like on a phone'),
                  value: s.naturalScroll,
                  onChanged: (v) => s.naturalScroll = v,
                ),
                label(context, 'Primary mouse button'),
                const SizedBox(height: 8),
                SegmentedButton<bool>(
                  showSelectedIcon: false,
                  segments: const [
                    ButtonSegment(value: false, label: Text('Left')),
                    ButtonSegment(value: true, label: Text('Right')),
                  ],
                  selected: {s.primaryRight},
                  onSelectionChanged: (v) => s.primaryRight = v.first,
                ),
                const SizedBox(height: 4),
                note(context, 'Right = for left-handed use: taps and the left touchpad button right-click, and the other way round.'),
                const SizedBox(height: 12),
                label(context, 'Three fingers up'),
                const SizedBox(height: 8),
                SegmentedButton<bool>(
                  showSelectedIcon: false,
                  segments: const [
                    ButtonSegment(value: false, label: Text('Restore windows')),
                    ButtonSegment(value: true, label: Text('Task view')),
                  ],
                  selected: {s.threeUpTaskView},
                  onSelectionChanged: (v) => s.threeUpTaskView = v.first,
                ),
                const SizedBox(height: 4),
                note(context, 'Three fingers down minimises all windows; left / right switches apps (keep sliding to pick one, lift to switch).'),
                SwitchListTile(
                  contentPadding: EdgeInsets.zero,
                  title: const Text('Vibrate on click'),
                  value: s.haptics,
                  onChanged: (v) => s.haptics = v,
                ),

                section(context, 'Keyboard'),
                label(context, 'When I click a text box on the PC'),
                const SizedBox(height: 8),
                SegmentedButton<TextBoxAction>(
                  showSelectedIcon: false,
                  segments: const [
                    ButtonSegment(value: TextBoxAction.popUp, label: Text('Show keyboard')),
                    ButtonSegment(value: TextBoxAction.nothing, label: Text('Do nothing')),
                  ],
                  selected: {s.textBoxAction},
                  onSelectionChanged: (v) => s.textBoxAction = v.first,
                ),
                SwitchListTile(
                  contentPadding: EdgeInsets.zero,
                  title: const Text('Word suggestions while typing'),
                  subtitle: const Text("Your phone keyboard's suggestions and autocorrect work when typing straight to the PC. "
                      'Letters still go right away; a picked or corrected word is fixed on the PC. '
                      'With some keyboards letters can arrive a moment late: then turn it off.'),
                  value: s.typingSuggestions,
                  onChanged: (v) => s.typingSuggestions = v,
                ),
                SwitchListTile(
                  contentPadding: EdgeInsets.zero,
                  title: const Text('Built-in floating keyboard'),
                  subtitle: const Text("On the Screen and Extra screen tabs: the app's own full keyboard floats over the picture "
                      "instead of the phone's keyboard, so the PC stays visible. Drag it by its handle; - / + resize it."),
                  value: s.builtInKeyboard,
                  onChanged: (v) => s.builtInKeyboard = v,
                ),
                label(context, 'Keyboard on the Screen and Extra screen tabs'),
                const SizedBox(height: 8),
                SegmentedButton<bool>(
                  showSelectedIcon: false,
                  segments: const [
                    ButtonSegment(value: true, label: Text('Floating')),
                    ButtonSegment(value: false, label: Text('In the touchpad panel')),
                  ],
                  selected: {s.floatingKeyboard},
                  onSelectionChanged: (v) => s.floatingKeyboard = v.first,
                ),
                const SizedBox(height: 4),
                note(context, '"In the touchpad panel" is used in full screen while the panel is on; otherwise it floats.'),

                section(context, 'Screen and extra screen'),
                SwitchListTile(
                  contentPadding: EdgeInsets.zero,
                  title: const Text('Keep screen on'),
                  subtitle: const Text('While viewing the PC screen or using the phone as an extra screen'),
                  value: s.keepScreenOn,
                  onChanged: (v) => s.keepScreenOn = v,
                ),
                if (VideoDecoder.supported)
                  SwitchListTile(
                    contentPadding: EdgeInsets.zero,
                    title: const Text('Smooth video over Wi-Fi'),
                    subtitle: const Text('Sends the PC screen as video (sharper, up to 30 frames a second). '
                        'Turn off if the picture misbehaves; Bluetooth always uses still pictures.'),
                    value: s.videoStream,
                    onChanged: (v) => s.videoStream = v,
                  ),
                if (VideoDecoder.supported && s.videoStream) ...[
                  label(context, 'Video quality (Screen and Extra screen)'),
                  const SizedBox(height: 8),
                  Wrap(spacing: 8, runSpacing: 8, children: [
                    for (final (lines, fps) in videoQualities)
                      ChoiceChip(
                        label: Text(videoQualityLabel(lines, fps)),
                        selected: s.videoLines == lines && s.videoFps == fps,
                        onSelected: (_) {
                          s.videoLines = lines;
                          s.videoFps = fps;
                        },
                      ),
                  ]),
                  const SizedBox(height: 4),
                  note(context, 'Also in the round menu in full screen; changes apply right away.'),
                ],
                SwitchListTile(
                  contentPadding: EdgeInsets.zero,
                  title: const Text('Show the touchpad when entering full screen'),
                  subtitle: const Text('Otherwise it starts hidden behind the arrow on the edge. Drag the divider to resize it; '
                      'drag past the end (or use its corner arrow) to hide it.'),
                  value: s.splitPanel,
                  onChanged: (v) => s.splitPanel = v,
                ),
                label(context, 'Full-screen menu button: ${(s.menuOpacity * 100).round()}% visible'),
                Slider(value: s.menuOpacity, min: 0.15, max: 1.0, divisions: 17, onChanged: (v) => s.menuOpacity = v),
                if (s.splitPanel) ...[
                  Text('Picture ${(s.splitRatio * 100).round()}%  ·  touchpad ${(100 - s.splitRatio * 100).round()}%',
                      style: Theme.of(context).textTheme.bodySmall),
                  Slider(value: s.splitRatio, min: Store.splitMin, max: Store.splitMax, divisions: 11, onChanged: (v) => s.splitRatio = v),
                ],
              ]),
            ),
          );
        },
      ),
    );
  }

  void _showConnectionDetails(BuildContext context) {
    final t = _c.transport;
    final rows = <(String, String)>[
      ('PC', _c.pc.name),
      ('Connected over', _c.connected ? t.label : 'Not connected'),
      if (t is WsTransport) ("PC's address", '${t.host}:${_c.pc.port}'),
      if (t is BleTransport) ("PC's Bluetooth name", t.deviceName.isEmpty ? '(not advertised)' : t.deviceName),
      if (t is BleTransport) ("PC's Bluetooth id", t.deviceId),
      if (_c.seenAs.isNotEmpty) ('PC sees this phone as', _c.seenAs),
      ('Screen view', !_c.screenAllowed ? 'Off on the PC' : (_c.slowLink ? 'Low quality (Bluetooth)' : 'Full quality')),
      ('Extra screen', !_c.extraAllowed ? 'Off on the PC' : (_c.extraState == ExtraState.on ? 'On' : 'Available')),
    ];
    showModalBottomSheet(
      context: context,
      showDragHandle: true,
      builder: (_) => ListenableBuilder(
        listenable: Listenable.merge([_c, _unlock]),
        builder: (ctx, _) => SafeArea(
        child: Padding(
          padding: const EdgeInsets.fromLTRB(20, 0, 20, 20),
          child: Column(mainAxisSize: MainAxisSize.min, crossAxisAlignment: CrossAxisAlignment.start, children: [
            Text('Connection', style: Theme.of(ctx).textTheme.titleLarge),
            const SizedBox(height: 12),
            for (final (k, v) in rows)
              Padding(
                padding: const EdgeInsets.symmetric(vertical: 6),
                child: Row(crossAxisAlignment: CrossAxisAlignment.start, children: [
                  SizedBox(width: 170, child: Text(k, style: TextStyle(color: Theme.of(ctx).colorScheme.outline))),
                  Expanded(child: SelectableText(v)),
                ]),
              ),
            if (_unlockSupportedHere)
              Padding(
                padding: const EdgeInsets.symmetric(vertical: 6),
                child: Row(crossAxisAlignment: CrossAxisAlignment.start, children: [
                  SizedBox(width: 170, child: Text('Fingerprint unlock', style: TextStyle(color: Theme.of(ctx).colorScheme.outline))),
                  Expanded(child: Text(_unlockLabel(_unlock.status))),
                ]),
              ),
            if (_unlockButton(ctx) case final b?) Padding(padding: const EdgeInsets.only(top: 12), child: b),
            if (_c.connected && _canSwitch)
              Padding(
                padding: const EdgeInsets.only(top: 12),
                child: FilledButton.tonalIcon(
                  onPressed: () {
                    Navigator.pop(ctx);
                    _switchLink();
                  },
                  icon: Icon(_onBluetooth ? Icons.wifi : Icons.bluetooth),
                  label: Text(_onBluetooth ? 'Switch to network (Wi-Fi)' : 'Switch to Bluetooth'),
                ),
              ),
            if (t is BleTransport)
              Padding(
                padding: const EdgeInsets.only(top: 12),
                child: Text(
                  "PC Remote uses Bluetooth Low Energy without pairing, so the phone and PC won't list each other "
                  "under \"Paired\" or \"Connected\" devices in their Bluetooth settings. The connection is shown here and "
                  "in the PC app's \"Connected devices\" list.",
                  style: TextStyle(color: Theme.of(ctx).colorScheme.outline, fontSize: 12),
                ),
              ),
          ]),
        ),
      ),
      ),
    );
  }
}
