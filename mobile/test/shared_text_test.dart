import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:pc_remote/widgets/shared_text.dart';

void main() {
  testWidgets('"Send to my phone": the link shows with its PC, and Copy puts it on the clipboard', (tester) async {
    String? copied;
    tester.binding.defaultBinaryMessenger.setMockMethodCallHandler(SystemChannels.platform, (call) async {
      if (call.method == 'Clipboard.setData') copied = (call.arguments as Map)['text'] as String?;
      return null;
    });
    const link = 'pcremote://join?n=LAPTOP&id=1';
    await tester.pumpWidget(MaterialApp(
      home: Scaffold(
        body: Builder(
          builder: (ctx) => TextButton(
            onPressed: () => showSharedText(ctx, from: 'LAPTOP', title: 'Invite link for LAPTOP', text: link),
            child: const Text('open'),
          ),
        ),
      ),
    ));
    await tester.tap(find.text('open'));
    await tester.pumpAndSettle();
    expect(find.text('Invite link for LAPTOP'), findsOneWidget);
    expect(find.text('From LAPTOP'), findsOneWidget);
    expect(find.text(link), findsOneWidget);
    await tester.tap(find.text('Copy'));
    await tester.pumpAndSettle();
    expect(copied, link);
    expect(find.text('Invite link for LAPTOP'), findsNothing);
  });
}
