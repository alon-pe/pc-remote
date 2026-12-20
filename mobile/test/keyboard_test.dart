import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:pc_remote/connection.dart';
import 'package:pc_remote/models.dart';
import 'package:pc_remote/storage.dart';
import 'package:pc_remote/widgets/full_keyboard.dart';
import 'package:pc_remote/widgets/keyboard_panel.dart';
import 'package:pc_remote/widgets/shortcuts.dart';
import 'package:pc_remote/widgets/touchpad.dart';
import 'package:shared_preferences/shared_preferences.dart';

import 'unlock_test.dart' show FakeTransport;

void main() {
  setUp(() async {
    SharedPreferences.setMockInitialValues({});
    await Store.init();
  });

  PcConnection conn(FakeTransport t) => PcConnection.forTest(PcEntry(id: 'pc', name: 'PC'), t, welcome: {'t': 'welcome'});

  Future<void> show(WidgetTester tester, Widget child) =>
      tester.pumpWidget(MaterialApp(home: Scaffold(body: SizedBox(width: 600, height: 500, child: child))));

  testWidgets('built-in keyboard: letters as keys, Shift once, symbols as text', (tester) async {
    final t = FakeTransport();
    await show(tester, Align(alignment: Alignment.bottomCenter, child: FullKeyboard(conn: conn(t))));
    final sent = t.sent.where((m) => m['t'] == 'k' || m['t'] == 'txt');

    await tester.tap(find.text('a'));
    await tester.tap(find.byIcon(Icons.arrow_upward)); // Shift
    await tester.pump();
    await tester.tap(find.text('B'));
    await tester.pump();
    await tester.tap(find.text('c')); // Shift is used up
    await tester.tap(find.text('?123'));
    await tester.pump();
    await tester.tap(find.text('!'));
    await tester.tap(find.text('Ctrl'));
    await tester.pump();
    await tester.tap(find.text('ABC'));
    await tester.pump();
    await tester.tap(find.text('v'));
    await tester.pump(const Duration(milliseconds: 100));

    final list = sent.toList();
    expect(list[0], {'t': 'k', 'k': 'a'});
    expect(list[1], {'t': 'k', 'k': 'b', 'mods': ['shift']});
    expect(list[2], {'t': 'k', 'k': 'c'});
    expect(list[3], {'t': 'txt', 'v': '!'});
    expect(list[4], {'t': 'k', 'k': 'v', 'mods': ['ctrl']});

    // The language key: Alt+Shift (Windows' default "next language").
    await tester.tap(find.byIcon(Icons.language));
    await tester.pump();
    expect(t.sent.last, {'t': 'k', 'k': 'shift', 'mods': ['alt']});
  });

  testWidgets('shortcuts: Recent and ★ Pinned tabs; opens on Pinned once something is pinned', (tester) async {
    final t = FakeTransport();
    await show(tester, ShortcutsSheet(conn: conn(t), ctrlAltDel: (_, __) async {}));

    await tester.tap(find.text('Copy'));
    await tester.pump();
    expect(t.sent.last, {'t': 'k', 'k': 'c', 'mods': ['ctrl']});
    expect(Store.instance.recentShortcuts, ['copy']);

    await tester.longPress(find.text('Paste').first);
    await tester.pump();
    expect(Store.instance.pinnedShortcuts, ['paste']);

    tester.widget<ChoiceChip>(find.widgetWithText(ChoiceChip, 'Recent')).onSelected!(true);
    await tester.pump();
    expect(find.text('Copy'), findsOneWidget);
    expect(find.text('Cut'), findsNothing);

    // Opened again: starts on ★ Pinned.
    await tester.pumpWidget(const SizedBox());
    await show(tester, ShortcutsSheet(conn: conn(t), ctrlAltDel: (_, __) async {}));
    expect(find.text('Paste'), findsOneWidget);
    expect(find.text('Copy'), findsNothing);

    // Only the last 5 are kept, newest first.
    for (final id in ['a', 'b', 'c', 'd', 'e', 'f']) {
      Store.instance.noteShortcutUsed(id);
    }
    expect(Store.instance.recentShortcuts, ['f', 'e', 'd', 'c', 'b']);
  });

  testWidgets('Media tab: big buttons send the media keys', (tester) async {
    final t = FakeTransport();
    await show(tester, ShortcutsSheet(conn: conn(t), ctrlAltDel: (_, __) async {}));
    await tester.scrollUntilVisible(find.text('Media'), 100, scrollable: find.byType(Scrollable).first);
    tester.widget<ChoiceChip>(find.widgetWithText(ChoiceChip, 'Media')).onSelected!(true);
    await tester.pump();
    for (final (icon, key) in [(Icons.volume_up, 'volumeup'), (Icons.volume_off, 'mute'), (Icons.play_arrow, 'playpause'), (Icons.skip_next, 'nexttrack')]) {
      await tester.tap(find.byIcon(icon));
      await tester.pump(const Duration(milliseconds: 50));
      expect(t.sent.last, {'t': 'k', 'k': key});
    }
  });

  testWidgets('System tab: Settings pages only when the PC can open them', (tester) async {
    for (final newPc in [true, false]) {
      final t = FakeTransport();
      final c = PcConnection.forTest(PcEntry(id: 'pc', name: 'PC'), t, welcome: {'t': 'welcome', if (newPc) 'keys': ['numpad', 'settings']});
      await show(tester, ShortcutsSheet(conn: c, ctrlAltDel: (_, __) async {}));
      await tester.scrollUntilVisible(find.text('System'), 100, scrollable: find.byType(Scrollable).first);
    tester.widget<ChoiceChip>(find.widgetWithText(ChoiceChip, 'System')).onSelected!(true);
      await tester.pump();
      expect(find.text('Project'), findsOneWidget);
      expect(find.text('Bluetooth settings'), newPc ? findsOneWidget : findsNothing);
      if (newPc) {
        await tester.tap(find.text('Bluetooth settings'));
        await tester.pump();
        expect(t.sent.last, {'t': 'settings', 'page': 'bluetooth'});
      }
      await tester.pumpWidget(const SizedBox());
    }
  });

  testWidgets('Numbers tab follows Num Lock: Home / arrows when off, digits when on', (tester) async {
    final t = FakeTransport();
    final c = PcConnection.forTest(PcEntry(id: 'pc', name: 'PC'), t, welcome: {'t': 'welcome', 'keys': ['numpad', 'settings'], 'numLock': false});
    await show(tester, ShortcutsSheet(conn: c, ctrlAltDel: (_, __) async {}));
    tester.widget<ChoiceChip>(find.widgetWithText(ChoiceChip, 'Numbers')).onSelected!(true);
    await tester.pump();
    expect(find.text('Home'), findsOneWidget);
    expect(find.text('PgDn'), findsOneWidget);
    await tester.tap(find.text('Home'));
    await tester.pump(const Duration(milliseconds: 50));
    expect(t.sent.last, {'t': 'k', 'k': 'num7'}); // the real key: Windows decides what it does

    t.reply({'t': 'locks', 'num': true});
    await tester.pump();
    await tester.pump();
    expect(find.text('Home'), findsNothing);
    expect(find.text('7'), findsOneWidget);
  });

  testWidgets('touchpad: three fingers down minimise, sideways opens the app switcher', (tester) async {
    final t = FakeTransport();
    await show(tester, Touchpad(conn: conn(t), showButtons: false));
    final center = tester.getCenter(find.byType(Touchpad));

    Future<void> swipe(Offset step, int steps) async {
      final g = [for (var i = 0; i < 3; i++) await tester.startGesture(center + Offset(i * 40.0 - 40, 0), pointer: 10 + i)];
      await tester.pump(const Duration(milliseconds: 20));
      for (var n = 0; n < steps; n++) {
        for (final x in g) {
          await x.moveBy(step);
        }
        await tester.pump(const Duration(milliseconds: 16));
      }
      for (final x in g) {
        await x.up();
      }
      await tester.pump(const Duration(milliseconds: 400));
    }

    await swipe(const Offset(0, 20), 5);
    expect(t.sent.where((m) => m['t'] == 'k').toList(), [{'t': 'k', 'k': 'm', 'mods': ['win']}]);

    t.sent.clear();
    await swipe(const Offset(0, -20), 5);
    expect(t.sent.where((m) => m['t'] == 'k').toList(), [{'t': 'k', 'k': 'm', 'mods': ['win', 'shift']}]);

    t.sent.clear();
    await swipe(const Offset(-20, 0), 10);
    final keys = t.sent.where((m) => const {'k', 'kd', 'ku'}.contains(m['t'])).toList();
    expect(keys.first, {'t': 'kd', 'k': 'alt'});
    expect(keys[1], {'t': 'k', 'k': 'tab', 'mods': ['shift']});
    expect(keys.where((m) => m['k'] == 'left'), isNotEmpty);
    expect(keys.last, {'t': 'ku', 'k': 'alt'});
    expect(t.sent.where((m) => m['t'] == 'b'), isEmpty); // no clicks
  });

  test('primary mouse button "Right" swaps the buttons everywhere', () {
    final t = FakeTransport();
    final c = conn(t);
    c.mouseButton('l');
    Store.instance.primaryRight = true;
    c.mouseButton('l', 'down');
    c.mouseButton('r');
    final b = t.sent.where((m) => m['t'] == 'b').map((m) => m['b']).toList();
    expect(b, ['l', 'r', 'l']);
  });

  testWidgets('Numbers tab: number-pad keys when the PC knows them, text otherwise', (tester) async {
    for (final newPc in [true, false]) {
      final t = FakeTransport();
      final c = PcConnection.forTest(PcEntry(id: 'pc', name: 'PC'), t, welcome: {'t': 'welcome', if (newPc) 'keys': ['numpad']});
      await show(tester, ShortcutsSheet(conn: c, ctrlAltDel: (_, __) async {}));
      tester.widget<ChoiceChip>(find.widgetWithText(ChoiceChip, 'Numbers')).onSelected!(true);
      await tester.pump();
      await tester.tap(find.text('7'));
      await tester.tap(find.text('='));
      await tester.pump(const Duration(milliseconds: 50));
      final sent = t.sent.where((m) => m['t'] == 'k' || m['t'] == 'txt').toList();
      expect(sent, newPc
          ? [{'t': 'k', 'k': 'num7'}, {'t': 'k', 'k': 'numenter'}]
          : [{'t': 'txt', 'v': '7'}, {'t': 'txt', 'v': '='}]);
      await tester.pumpWidget(const SizedBox());
    }
  });

  testWidgets('keyboard bar: Ctrl + Alt shows the combination; Send presses it', (tester) async {
    final t = FakeTransport();
    await show(tester, QuickKeyboard(conn: conn(t)));
    await tester.tap(find.text('Ctrl'));
    await tester.pump();
    await tester.tap(find.text('Alt'));
    await tester.pump();
    expect(find.text('Ctrl + Alt + …'), findsOneWidget);
    await tester.tap(find.text('Send'));
    await tester.pump();
    expect(t.sent.last, {'t': 'k', 'k': 'alt', 'mods': ['ctrl']});
    expect(find.text('Ctrl + Alt + …'), findsNothing);
  });

  testWidgets('Numbers in a short panel (phone sideways, full screen): keys stay usable and the pad scrolls', (tester) async {
    final t = FakeTransport();
    final c = PcConnection.forTest(PcEntry(id: 'pc', name: 'PC'), t, welcome: {'t': 'welcome', 'keys': ['numpad']});
    await tester.pumpWidget(MaterialApp(home: Scaffold(body: Align(alignment: Alignment.topLeft,
        child: SizedBox(width: 420, height: 230, child: ShortcutsSheet(conn: c, ctrlAltDel: (_, __) async {}))))));
    await tester.scrollUntilVisible(find.widgetWithText(ChoiceChip, 'Numbers'), 100, scrollable: find.byType(Scrollable).first);
    tester.widget<ChoiceChip>(find.widgetWithText(ChoiceChip, 'Numbers')).onSelected!(true);
    await tester.pump();
    expect(tester.takeException(), isNull); // no overflow
    final key7 = tester.getSize(find.ancestor(of: find.text('7'), matching: find.byType(Container)).first);
    expect(key7.height, greaterThanOrEqualTo(40));
    expect(key7.width, lessThan(key7.height * 1.6)); // not stretched flat
    expect(find.byType(SingleChildScrollView), findsOneWidget);
    // The last row is reachable by scrolling.
    await tester.drag(find.byType(SingleChildScrollView), const Offset(0, -300));
    await tester.pump();
    await tester.tap(find.text('.'));
    await tester.pump(const Duration(milliseconds: 50));
    expect(t.sent.last, {'t': 'k', 'k': 'numdot'});
  });

  testWidgets('search opens from the icon and closes again (no box taking room until then)', (tester) async {
    final t = FakeTransport();
    await show(tester, ShortcutsSheet(conn: conn(t), ctrlAltDel: (_, __) async {}));
    expect(find.byType(TextField), findsNothing);
    await tester.tap(find.byTooltip('Find a shortcut'));
    await tester.pump();
    await tester.enterText(find.byType(TextField), 'undo');
    await tester.pump();
    expect(find.text('Undo'), findsOneWidget);
    expect(find.text('Copy'), findsNothing);
    await tester.tap(find.byTooltip('Close search'));
    await tester.pump();
    expect(find.byType(TextField), findsNothing);
    expect(find.byType(ChoiceChip), findsWidgets);
  });
}
