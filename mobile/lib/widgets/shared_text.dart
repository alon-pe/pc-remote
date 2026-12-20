import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import '../links.dart';
import '../storage.dart';

/// A link (or text) a PC sent to this phone with "Send to my phone": copy it, or share it (WhatsApp, SMS, mail…).
Future<void> showSharedText(BuildContext context, {required String from, required String title, required String text}) {
  return showDialog<void>(
    context: context,
    builder: (ctx) => AlertDialog(
      icon: const Icon(Icons.link),
      title: Text(title.isNotEmpty ? title : 'From $from'),
      content: Column(mainAxisSize: MainAxisSize.min, crossAxisAlignment: CrossAxisAlignment.start, children: [
        Text('From $from', style: TextStyle(color: Theme.of(ctx).colorScheme.outline)),
        const SizedBox(height: 10),
        Container(
          padding: const EdgeInsets.all(10),
          decoration: BoxDecoration(color: Theme.of(ctx).colorScheme.surfaceContainerHigh, borderRadius: BorderRadius.circular(8)),
          child: SelectableText(text, maxLines: 6, style: const TextStyle(fontSize: 13)),
        ),
      ]),
      actions: [
        TextButton(onPressed: () => Navigator.pop(ctx), child: const Text('Close')),
        TextButton(
          onPressed: () {
            Clipboard.setData(ClipboardData(text: text)).then((_) => rememberOwnCopy());
            Navigator.pop(ctx);
            ScaffoldMessenger.maybeOf(context)?.showSnackBar(const SnackBar(content: Text('Copied'), duration: Duration(seconds: 1)));
          },
          child: const Text('Copy'),
        ),
        FilledButton(
          onPressed: () {
            Navigator.pop(ctx);
            Links.share(Links.withHowTo(text, from), title: title.isNotEmpty ? title : 'Share');
          },
          child: const Text('Share'),
        ),
      ],
    ),
  );
}

/// This app just copied something: don't offer it back as "you copied a PC Remote link" when the app reopens.
Future<void> rememberOwnCopy() async {
  try {
    final stamp = await const MethodChannel('pcremote/device').invokeMethod<int>('clipStamp');
    if (stamp != null) Store.instance.lastClipOffered = stamp;
  } catch (_) {}
}
