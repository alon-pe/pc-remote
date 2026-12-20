import 'package:flutter/material.dart';

import '../storage.dart';

/// The app's own settings (the main page's gear). Settings for a connected PC stay in that PC's screen.
class SettingsScreen extends StatelessWidget {
  const SettingsScreen({super.key});

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    return Scaffold(
      appBar: AppBar(title: const Text('Settings')),
      body: ListenableBuilder(
        listenable: Store.instance,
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
        ]),
      ),
    );
  }
}
