import 'dart:async';
import 'dart:io';

import 'package:flutter/material.dart';

import '../connection.dart';
import '../models.dart';
import '../remote_link.dart';
import '../secure_channel.dart';
import '../storage.dart';
import 'remote_screen.dart';
import 'share_screen.dart';

/// Connects to [pc], asks for the password if needed, and opens the remote screen.
/// [onScan]: when the PC can't be reached, the message offers "Scan code" (the PC's current addresses).
/// [share]: the PC asked to see this phone's screen (its View phone code): share it instead of controlling the PC.
Future<void> connectTo(BuildContext context, PcEntry pc, {bool bluetooth = false, VoidCallback? onScan, bool share = false}) async {
  final nav = Navigator.of(context);
  final messenger = ScaffoldMessenger.of(context);

  final status = ValueNotifier('Connecting to ${pc.name}${bluetooth ? ' over Bluetooth' : ''}…');
  // Back or Cancel stops trying: the progress closes at once, and a connection that still comes through
  // afterwards is closed again.
  var cancelled = false;
  final cancelSignal = Completer<void>();
  var progressShown = false;
  void cancel() {
    if (cancelled) return;
    cancelled = true;
    cancelSignal.complete();
    if (progressShown) {
      progressShown = false;
      nav.pop();
    }
  }

  void showProgress() {
    progressShown = true;
    showDialog(
      context: context,
      barrierDismissible: false,
      builder: (_) => PopScope(
        canPop: false,
        onPopInvokedWithResult: (didPop, _) {
          if (!didPop) cancel();
        },
        child: AlertDialog(
          content: Row(children: [
            const CircularProgressIndicator(),
            const SizedBox(width: 20),
            Expanded(child: ValueListenableBuilder(valueListenable: status, builder: (_, text, __) => Text(text))),
          ]),
          actions: [TextButton(onPressed: cancel, child: const Text('Cancel'))],
        ),
      ),
    );
  }

  void hideProgress() {
    if (!progressShown) return;
    progressShown = false;
    nav.pop();
  }

  showProgress();
  PcConnection? conn;
  try {
    final opening = _open(pc, bluetooth, status);
    opening.then((c) {
      if (cancelled) c.disconnect();
    }, onError: (_) {});
    conn = await Future.any<PcConnection?>([opening, cancelSignal.future.then<PcConnection?>((_) => null)]);
    if (conn == null) return; // cancelled
    String? password;
    while (true) {
      try {
        final signedIn = await Future.any<bool>([
          conn.login(
                  password: password,
                  onAsking: () => status.value = 'Waiting for someone at ${pc.name} to allow this phone…\n\n'
                      "Tip: on the PC, Always allow (trust) means it won't ask again.")
              .then((_) => true),
          cancelSignal.future.then((_) => false),
        ]);
        if (!signedIn) {
          await conn.disconnect();
          return;
        }
        break;
      } on PasswordRequired catch (e) {
        if (!context.mounted || cancelled) throw TimeoutException('cancelled');
        hideProgress(); // hide progress while asking
        password = await _askPassword(context, pc.name, e.wrong);
        if (password == null || !context.mounted) {
          await conn.disconnect();
          return;
        }
        status.value = 'Signing in…';
        showProgress();
      }
    }
    if (cancelled) {
      await conn.disconnect();
      return;
    }
    hideProgress();
    await nav.push(MaterialPageRoute(builder: (_) => share ? ShareScreen(conn: conn!) : RemoteScreen(conn: conn!)));
  } catch (e) {
    hideProgress();
    await conn?.disconnect();
    if (cancelled) return;
    if (e is PcIdentityChanged && nav.mounted) {
      await _identityWarning(nav.context, pc);
      return;
    }
    final unreachable = !bluetooth && _unreachable(e);
    // No internet key: the PC has Access from anywhere off, so only its home-network address is known.
    final noInternet = unreachable && pc.remoteKey == null;
    messenger.showSnackBar(SnackBar(
      content: Text(unreachable && pc.isPeerPhone
          ? "Couldn't reach ${pc.name}. Over the internet the two phones connect directly, and some mobile or "
              "work networks block that. Try again with one of the phones on Wi-Fi, or both on the same Wi-Fi."
          : noInternet
          ? "Couldn't reach ${pc.name}. It isn't on this network, and it doesn't allow connecting from other "
              "networks: on ${pc.name}, turn on Access from anywhere in PC Remote, then scan its code once."
          : unreachable && onScan != null
          ? "Couldn't reach ${pc.name}. Scan the Connect code in PC Remote on the PC to connect again."
          : _friendly(e, pc, bluetooth)),
      duration: const Duration(seconds: 5),
      persist: false, // goes away after 5 s even with the Scan code button
      action: unreachable && onScan != null ? SnackBarAction(label: 'Scan code', onPressed: onScan) : null,
    ));
  }
}

/// The saved addresses (all at once) and, when the PC allows access from anywhere, the meeting point at the same
/// time: the PC answers a knock with its current addresses (this network's too, if it changed) and a way over the
/// internet. Whichever connects first is used; the other is closed.
Future<PcConnection> _open(PcEntry pc, bool bluetooth, ValueNotifier<String> status) async {
  final link = !bluetooth && pc.remoteKey != null ? RemoteLink(pc.remoteKey!) : null;
  if (link == null) return PcConnection.open(pc, bluetooth: bluetooth);
  final offer = link.knock();
  if (!pc.hasWifi) {
    status.value = 'Connecting to ${pc.name} over the internet…';
    return PcConnection.open(pc, offer: await offer);
  }

  final done = Completer<PcConnection>();
  var failed = 0;
  Object? lastError;
  void win(PcConnection c) => done.isCompleted ? c.disconnect() : done.complete(c);
  void fail(Object e) {
    if (done.isCompleted) return;
    if (e is PcIdentityChanged) return done.completeError(e); // never fall back to another route on this
    lastError = e;
    if (++failed == 2) done.completeError(lastError!);
  }

  PcConnection.open(pc).then(win, onError: (Object e) {
    if (!done.isCompleted && failed == 0) {
      status.value = pc.isPeerPhone
          ? 'Not on this Wi-Fi. Connecting to ${pc.name} over the internet…'
          : 'Not found at its saved address. Asking ${pc.name} where it is now…';
    }
    fail(e);
  });
  offer.then((o) {
    if (done.isCompleted) {
      o.port?.close(); // reached it already: the internet route isn't needed
      return;
    }
    PcConnection.open(pc, offer: o).then(win, onError: fail);
  }, onError: fail);
  return done.future;
}

/// The PC couldn't be reached at all (as opposed to refusing, a wrong password or an identity change).
bool _unreachable(Object e) {
  if (e is PcBusy || e is PcIdentityChanged || e is PcNeedsUpdate || e is RemoteRefused) return false;
  final s = e.toString();
  return e is TimeoutException || e is RemoteUnavailable || e is SocketException ||
      s.contains('Connection refused') || s.contains('timed out') || s.contains('WebSocket');
}

/// The device answering isn't the PC this phone paired with (its identity key changed).
Future<void> _identityWarning(BuildContext context, PcEntry pc) async {
  final forget = await showDialog<bool>(
    context: context,
    builder: (ctx) => AlertDialog(
      icon: const Icon(Icons.gpp_bad_outlined),
      title: const Text("This isn't the PC you paired with"),
      content: Text(
        'The device answering as "${pc.name}" has a different security key. That can happen if PC Remote was '
        'reinstalled or its settings were reset — or if another device is pretending to be your PC.\n\n'
        "If you trust this PC, forget it here and pair again by scanning the Connect code in PC Remote on the PC.",
      ),
      actions: [
        TextButton(onPressed: () => Navigator.pop(ctx, false), child: const Text('Cancel')),
        FilledButton(onPressed: () => Navigator.pop(ctx, true), child: const Text('Forget this PC')),
      ],
    ),
  );
  if (forget == true) await Store.instance.forgetPc(pc.id);
}

String _friendly(Object e, PcEntry pc, bool bluetooth) {
  final s = e.toString();
  if (e is PcBusy) return e.message;
  if (e is RemoteRefused || e is RemoteUnavailable) return e.toString();
  if (e is PcNeedsUpdate) return e.toString();
  if (e is TimeoutException) return '${pc.name} did not answer. Is PC Remote running on it?';
  if (e is SocketException && e.message.startsWith("Couldn't")) return e.message;
  if (bluetooth) return 'Bluetooth connection failed. Make sure the PC is nearby and PC Remote has Bluetooth turned on.';
  if (s.contains('Connection refused') || s.contains('timed out') || s.contains('SocketException') || s.contains('WebSocket')) {
    return "Couldn't reach ${pc.name}. Check that both are on the same Wi-Fi and Windows Firewall allows PC Remote.";
  }
  return 'Connection failed: $s';
}

Future<String?> _askPassword(BuildContext context, String pcName, bool wrong) {
  final ctrl = TextEditingController();
  return showDialog<String>(
    context: context,
    builder: (ctx) => AlertDialog(
      title: Text('Password for $pcName'),
      content: TextField(
        controller: ctrl,
        autofocus: true,
        obscureText: true,
        decoration: InputDecoration(
          labelText: 'Password',
          errorText: wrong ? 'Wrong password, try again' : null,
        ),
        onSubmitted: (v) => Navigator.pop(ctx, v),
      ),
      actions: [
        TextButton(onPressed: () => Navigator.pop(ctx), child: const Text('Cancel')),
        FilledButton(onPressed: () => Navigator.pop(ctx, ctrl.text), child: const Text('Connect')),
      ],
    ),
  );
}
