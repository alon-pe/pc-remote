import 'package:flutter/material.dart';

import '../storage.dart';
import '../update_check.dart';
import 'home_screen.dart' show UpdateCard;

/// The app's own settings (the main page's gear). Settings for a connected PC stay in that PC's screen.
class SettingsScreen extends StatefulWidget {
  const SettingsScreen({super.key});

  @override
  State<SettingsScreen> createState() => _SettingsScreenState();
}

class _SettingsScreenState extends State<SettingsScreen> {
  /// What the check button found, shown under the versions until the next check.
  String? _result;

  @override
  void initState() {
    super.initState();
    PhoneUpdate.instance.loadCurrent();
  }

  Future<void> _checkNow() async {
    setState(() => _result = null);
    final u = PhoneUpdate.instance;
    final found = await u.check(force: true);
    if (!mounted) return;
    setState(() => _result = u.checkError ?? (found ? null : 'PC Remote is up to date.'));
  }

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    return Scaffold(
      appBar: AppBar(title: const Text('Settings')),
      body: ListenableBuilder(
        listenable: Listenable.merge([Store.instance, PhoneUpdate.instance]),
        builder: (context, _) => ListView(padding: const EdgeInsets.fromLTRB(16, 8, 16, 24), children: [
          Padding(
            padding: const EdgeInsets.fromLTRB(4, 8, 4, 10),
            child: Text('Theme', style: TextStyle(color: scheme.primary, fontWeight: FontWeight.w600)),
          ),
          SegmentedButton<String>(
            segments: const [
              ButtonSegment(value: 'system', icon: Icon(Icons.brightness_auto_outlined), label: Text('Device')),
              ButtonSegment(value: 'light', icon: Icon(Icons.light_mode_outlined), label: Text('Light')),
              ButtonSegment(value: 'dark', icon: Icon(Icons.dark_mode_outlined), label: Text('Dark')),
            ],
            selected: {Store.instance.themeMode},
            showSelectedIcon: false,
            onSelectionChanged: (v) => Store.instance.themeMode = v.first,
          ),
          Padding(
            padding: const EdgeInsets.fromLTRB(4, 10, 4, 0),
            child: Text(
              'Device follows the phone (light by day, dark at night if the phone does that). '
              "A PC's screen and the keyboard stay dark either way.",
              style: TextStyle(fontSize: 12, color: scheme.outline),
            ),
          ),
          const SizedBox(height: 18),
          _versions(context, scheme),
        ]),
      ),
    );
  }

  /// Versions: this phone's app, each saved PC's app (as reported when it last connected), the latest release,
  /// and a button that checks GitHub now.
  Widget _versions(BuildContext context, ColorScheme scheme) {
    final u = PhoneUpdate.instance;
    final known = Store.instance.pcVersions;
    final pcs = Store.instance.savedPcs;
    final small = TextStyle(fontSize: 12, color: scheme.outline);
    Widget row(String label, String value, {String? note}) => Padding(
          padding: const EdgeInsets.symmetric(vertical: 4),
          child: Row(crossAxisAlignment: CrossAxisAlignment.start, children: [
            Expanded(child: Text(label)),
            const SizedBox(width: 12),
            Column(crossAxisAlignment: CrossAxisAlignment.end, children: [
              Text(value, style: const TextStyle(fontWeight: FontWeight.w600)),
              if (note != null) Text(note, style: small),
            ]),
          ]),
        );
    return Column(crossAxisAlignment: CrossAxisAlignment.stretch, children: [
      Padding(
        padding: const EdgeInsets.fromLTRB(4, 0, 0, 2),
        child: Row(children: [
          Expanded(child: Text('Versions', style: TextStyle(color: scheme.primary, fontWeight: FontWeight.w600))),
          u.checking
              ? const Padding(padding: EdgeInsets.all(12), child: SizedBox(width: 20, height: 20, child: CircularProgressIndicator(strokeWidth: 2)))
              : IconButton(tooltip: 'Check for updates', icon: const Icon(Icons.refresh), onPressed: _checkNow),
        ]),
      ),
      Card(
        margin: EdgeInsets.zero,
        child: Padding(
          padding: const EdgeInsets.fromLTRB(16, 10, 16, 10),
          child: Column(crossAxisAlignment: CrossAxisAlignment.stretch, children: [
            row('This phone', u.current.isEmpty ? '…' : u.current),
            if (pcs.isEmpty) row('PC app', '–', note: 'connect to a PC to see it'),
            for (final pc in pcs)
              row(pc.name, known[pc.id] ?? '–', note: known[pc.id] == null ? 'shows after it connects (PC 1.7.13 or later)' : null),
            if (u.latestPhone != null) ...[
              const Divider(height: 18),
              row('Latest release', 'phone ${u.latestPhone}', note: u.latestPc == null ? null : 'PC ${u.latestPc}'),
            ],
          ]),
        ),
      ),
      if (u.available != null) ...[
        const SizedBox(height: 4),
        const UpdateCard(),
      ] else if (_result != null)
        Padding(
          padding: const EdgeInsets.fromLTRB(4, 10, 4, 0),
          child: Row(children: [
            Icon(u.checkError == null ? Icons.check_circle_outline : Icons.error_outline, size: 18,
                color: u.checkError == null ? Colors.green : scheme.error),
            const SizedBox(width: 8),
            Expanded(child: Text(_result!)),
          ]),
        ),
      Padding(
        padding: const EdgeInsets.fromLTRB(4, 10, 4, 0),
        child: Text('PC Remote also checks by itself when you open it. A PC updates from its own Update button.', style: small),
      ),
    ]);
  }
}
