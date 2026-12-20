import 'dart:convert';
import 'dart:math';

import 'package:crypto/crypto.dart' as hashes;
import 'package:flutter/foundation.dart';
import 'package:flutter/services.dart';
import 'package:shared_preferences/shared_preferences.dart';

import 'models.dart';

enum TextBoxAction { popUp, nothing }

/// Saved PCs and controller preferences.
class Store extends ChangeNotifier {
  Store._(this._prefs);

  static late Store instance;

  static Future<void> init() async {
    instance = Store._(await SharedPreferences.getInstance());
    instance._load();
    await instance._stablePhoneId();
  }

  /// This phone's id comes from Android's own id for this app on this phone, so it stays the same after the
  /// app is uninstalled and installed again (PCs keep recognising it: "My phone", trusted, files allowed).
  /// An id made earlier at random is replaced once; the old one is told to PCs ([previousPhoneId]) so they
  /// carry its settings over.
  Future<void> _stablePhoneId() async {
    String? androidId;
    try {
      androidId = await const MethodChannel('pcremote/device').invokeMethod<String>('androidId');
    } catch (_) {}
    if (androidId == null || androidId.isEmpty) return; // not Android (tests): keep a random one
    final stable = hashes.sha256.convert(utf8.encode('pcremote-phone|$androidId')).toString().substring(0, 32);
    final current = _prefs.getString('phoneId');
    if (current == stable) return;
    if (current != null) await _prefs.setString('phoneIdPrevious', current);
    await _prefs.setString('phoneId', stable);
  }

  /// The id this phone had before [phoneId] became stable (sent to PCs so they move its settings over).
  String? get previousPhoneId => _prefs.getString('phoneIdPrevious');

  final SharedPreferences _prefs;
  List<PcEntry> savedPcs = [];

  /// Messages from PCs (invites, "Send to my phone" links) already shown, so they don't show again.
  List<String> get seenMessages => _prefs.getStringList('seenMessages') ?? const [];
  void markSeen(String id) {
    final l = [...seenMessages.where((e) => e != id), id];
    _prefs.setStringList('seenMessages', l.length > 100 ? l.sublist(l.length - 100) : l);
  }

  /// PCs allowed to send files to this phone (asked the first time each one sends a file).
  List<String> get filesFromPcs => _prefs.getStringList('filesFromPcs') ?? const [];
  void allowFilesFrom(String pcId) {
    if (filesFromPcs.contains(pcId)) return;
    _set(() => _prefs.setStringList('filesFromPcs', [...filesFromPcs, pcId]));
  }

  /// This phone's id, so a PC recognises it when it reconnects (its extra screen, "My phone", trust…).
  String get phoneId {
    var id = _prefs.getString('phoneId');
    if (id == null) {
      final r = Random.secure();
      id = List.generate(16, (_) => r.nextInt(256).toRadixString(16).padLeft(2, '0')).join();
      _prefs.setString('phoneId', id);
    }
    return id;
  }

  double get sensitivity => _prefs.getDouble('sensitivity') ?? 1.4;
  set sensitivity(double v) => _set(() => _prefs.setDouble('sensitivity', v));

  double get scrollSpeed => _prefs.getDouble('scrollSpeed') ?? 1.0;
  set scrollSpeed(double v) => _set(() => _prefs.setDouble('scrollSpeed', v));

  bool get naturalScroll => _prefs.getBool('naturalScroll') ?? true;
  set naturalScroll(bool v) => _set(() => _prefs.setBool('naturalScroll', v));

  /// Keep the phone screen awake on the Screen and Extra screen tabs (and while the extra screen is on).
  /// When the clipboard held a copied link the app already offered (so it asks once per copy).
  int get lastClipOffered => _prefs.getInt('lastClipOffered') ?? 0;
  set lastClipOffered(int v) => _set(() => _prefs.setInt('lastClipOffered', v));

  bool get keepScreenOn => _prefs.getBool('keepScreenOn') ?? true;
  set keepScreenOn(bool v) => _set(() => _prefs.setBool('keepScreenOn', v));

  bool get haptics => _prefs.getBool('haptics') ?? true;
  set haptics(bool v) => _set(() => _prefs.setBool('haptics', v));

  /// The phone keyboard's word suggestions and autocorrect while typing straight to the PC (off = every key
  /// goes on its own, the keyboard never sees a word).
  bool get typingSuggestions => _prefs.getBool('typingSuggestions') ?? false;
  set typingSuggestions(bool v) => _set(() => _prefs.setBool('typingSuggestions', v));

  /// What happens when you click a text box on the PC.
  // Stored as 0 = show keyboard, 2 = do nothing (1 was the old "go to Keyboard tab", now the same as 0).
  TextBoxAction get textBoxAction => (_prefs.getInt('textBoxAction') ?? 2) == 2 ? TextBoxAction.nothing : TextBoxAction.popUp;
  set textBoxAction(TextBoxAction v) => _set(() => _prefs.setInt('textBoxAction', v == TextBoxAction.nothing ? 2 : 0));

  /// Full screen: show a touchpad panel next to the PC picture.
  bool get splitPanel => _prefs.getBool('splitPanel') ?? false;
  set splitPanel(bool v) => _set(() => _prefs.setBool('splitPanel', v));

  /// Full screen: share of the space the PC picture gets (the touchpad panel gets the rest).
  double get splitRatio => _prefs.getDouble('splitRatio') ?? 0.6;
  set splitRatio(double v) => _set(() => _prefs.setDouble('splitRatio', v.clamp(splitMin, splitMax)));
  static const splitMin = 0.3, splitMax = 0.85;

  /// On the Screen and Extra screen tabs: the keyboard floats over the picture (true) or sits in the
  /// full-screen touchpad panel (false).
  bool get floatingKeyboard => _prefs.getBool('floatingKeyboard') ?? false;
  set floatingKeyboard(bool v) => _set(() => _prefs.setBool('floatingKeyboard', v));

  /// Ask for H.264 video over Wi-Fi (smoother, sharper) instead of JPEG pictures, when the phone can show it.
  /// The app's look: 'system' (follow the phone), 'light' or 'dark' (the look so far, the default).
  /// The PC app version each PC reported when it last connected (PC 1.7.13 and later), by PC id.
  Map<String, String> get pcVersions {
    try {
      return (jsonDecode(_prefs.getString('pcVersions') ?? '{}') as Map).map((k, v) => MapEntry(k as String, v as String));
    } catch (_) {
      return {};
    }
  }

  void setPcVersion(String id, String v) {
    final m = pcVersions;
    if (m[id] == v) return;
    m[id] = v;
    _set(() => _prefs.setString('pcVersions', jsonEncode(m)));
  }

  String get themeMode => _prefs.getString('themeMode') ?? 'dark';
  set themeMode(String v) => _set(() => _prefs.setString('themeMode', v));

  bool get videoStream => _prefs.getBool('videoStream') ?? true;
  set videoStream(bool v) => _set(() => _prefs.setBool('videoStream', v));

  /// The app's own floating keyboard (letters, numbers, symbols) instead of the phone's keyboard, so the PC
  /// picture stays visible. Off: the keyboard bar + the phone's own keyboard (as before).
  bool get builtInKeyboard => _prefs.getBool('builtInKeyboard') ?? false;
  set builtInKeyboard(bool v) => _set(() => _prefs.setBool('builtInKeyboard', v));

  /// Built-in keyboard size (0.8 – 1.3).
  double get keyboardScale => _prefs.getDouble('keyboardScale') ?? 1.0;
  set keyboardScale(double v) => _set(() => _prefs.setDouble('keyboardScale', v.clamp(0.8, 1.3)));

  /// Shortcuts pinned to the top of "More keys" (ids from widgets/shortcuts.dart).
  List<String> get pinnedShortcuts => _prefs.getStringList('pinnedShortcuts') ?? const [];

  /// Most recently used first, at most 5.
  List<String> get recentShortcuts => _prefs.getStringList('recentShortcuts') ?? const [];

  /// Returns true when it's pinned now.
  bool togglePinnedShortcut(String id) {
    final list = [...pinnedShortcuts];
    final pinned = !list.remove(id);
    if (pinned) list.add(id);
    _set(() => _prefs.setStringList('pinnedShortcuts', list));
    return pinned;
  }

  void noteShortcutUsed(String id) {
    final list = [id, ...recentShortcuts.where((x) => x != id)].take(5).toList();
    _set(() => _prefs.setStringList('recentShortcuts', list));
  }

  /// How visible the round menu button is in full screen while it's not being used (0.15 – 1).
  double get menuOpacity => _prefs.getDouble('menuOpacity') ?? 0.55;
  set menuOpacity(double v) => _set(() => _prefs.setDouble('menuOpacity', v.clamp(0.15, 1.0)));

  /// Primary mouse button: false = left (default), true = right (left-handed). Taps and the touchpad's
  /// buttons click with the primary button; two-finger taps / long presses with the other one.
  bool get primaryRight => _prefs.getBool('primaryRight') ?? false;
  set primaryRight(bool v) => _set(() => _prefs.setBool('primaryRight', v));

  /// H.264 video: 720 or 1080 lines, 30 or 60 frames a second (Screen tab quality menu).
  int get videoLines => _prefs.getInt('videoLines') ?? 1080;
  set videoLines(int v) => _set(() => _prefs.setInt('videoLines', v == 720 ? 720 : 1080));
  int get videoFps => _prefs.getInt('videoFps') ?? 30;
  set videoFps(int v) => _set(() => _prefs.setInt('videoFps', v == 60 ? 60 : 30));

  /// Three fingers up on the touchpad: true = Task view (like Windows touchpads), false = bring back the windows
  /// three fingers down minimised (default).
  bool get threeUpTaskView => _prefs.getBool('threeUpTaskView') ?? false;
  set threeUpTaskView(bool v) => _set(() => _prefs.setBool('threeUpTaskView', v));

  /// The extra screen's shape, kept until changed with "Turn 90°": null = follow how the phone is held.
  bool? get extraLandscape => _prefs.containsKey('extraLandscape') ? _prefs.getBool('extraLandscape') : null;
  set extraLandscape(bool? v) => _set(() => v == null ? _prefs.remove('extraLandscape') : _prefs.setBool('extraLandscape', v));

  /// 0 = data saver, 1 = balanced, 2 = sharp
  int get screenQuality => _prefs.getInt('screenQuality') ?? 1;
  set screenQuality(int v) => _set(() => _prefs.setInt('screenQuality', v));

  void _set(Future<bool> Function() write) {
    write();
    notifyListeners();
  }

  void _load() {
    final raw = _prefs.getString('pcs');
    if (raw == null) return;
    try {
      savedPcs = PcEntry.decodeList(raw);
    } catch (_) {
      savedPcs = [];
    }
  }

  Future<void> savePc(PcEntry pc) async {
    pc.saved = true;
    final i = savedPcs.indexWhere((e) => e.id == pc.id);
    if (i >= 0) {
      savedPcs[i].mergeFrom(pc);
    } else {
      savedPcs.insert(0, pc);
    }
    await _prefs.setString('pcs', PcEntry.encodeList(savedPcs));
    notifyListeners();
  }

  Future<void> forgetPc(String id) async {
    savedPcs.removeWhere((e) => e.id == id);
    await _prefs.setString('pcs', PcEntry.encodeList(savedPcs));
    notifyListeners();
  }
}
