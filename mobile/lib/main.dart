import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import 'screens/home_screen.dart';
import 'storage.dart';
import 'video.dart';

Future<void> main() async {
  WidgetsFlutterBinding.ensureInitialized();
  // cryptography_flutter registers itself: AES-GCM for screen frames uses the phone's hardware AES.
  await Store.init();
  await VideoDecoder.init(); // can this phone show H.264 video?
  SystemChrome.setSystemUIOverlayStyle(const SystemUiOverlayStyle(statusBarColor: Colors.transparent));
  runApp(const PcRemoteApp());
}

class PcRemoteApp extends StatelessWidget {
  const PcRemoteApp({super.key});

  static const accent = Color(0xFF4F8CFF);

  @override
  Widget build(BuildContext context) {
    ThemeData theme(Brightness b) => ThemeData(
          useMaterial3: true,
          colorScheme: ColorScheme.fromSeed(seedColor: accent, brightness: b),
          scaffoldBackgroundColor: b == Brightness.dark ? const Color(0xFF0F1115) : null,
        );

    // Settings › Theme: follow the phone, light or dark.
    return ListenableBuilder(
      listenable: Store.instance,
      builder: (context, _) => MaterialApp(
        title: 'PC Remote',
        debugShowCheckedModeBanner: false,
        theme: theme(Brightness.light),
        darkTheme: theme(Brightness.dark),
        themeMode: switch (Store.instance.themeMode) {
          'system' => ThemeMode.system,
          'light' => ThemeMode.light,
          _ => ThemeMode.dark,
        },
        home: const HomeScreen(),
      ),
    );
  }
}
