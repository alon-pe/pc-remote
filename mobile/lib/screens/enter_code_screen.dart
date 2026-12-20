import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import '../connect_code.dart';
import '../connection.dart';

/// "Enter a code": the 6 digits shown on the PC (Home › Code › Generate a code). Pops with the PC's Connect link.
class EnterCodeScreen extends StatefulWidget {
  const EnterCodeScreen({super.key});

  @override
  State<EnterCodeScreen> createState() => _EnterCodeScreenState();
}

class _EnterCodeScreenState extends State<EnterCodeScreen> {
  final _field = TextEditingController();
  final _focus = FocusNode();
  bool _busy = false;
  String? _error;

  @override
  void dispose() {
    _field.dispose();
    _focus.dispose();
    super.dispose();
  }

  Future<void> _go() async {
    final code = ConnectCode.clean(_field.text);
    if (code == null) {
      setState(() => _error = 'Type the 6 digits shown on the PC.');
      return;
    }
    setState(() {
      _busy = true;
      _error = null;
    });
    try {
      final link = await ConnectCode.join(code, deviceName: await PcConnection.deviceName());
      if (mounted) Navigator.pop(context, link);
    } catch (e) {
      if (mounted) {
        setState(() {
          _busy = false;
          _error = '$e';
        });
      }
    }
  }

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    final digits = _field.text;
    return Scaffold(
      appBar: AppBar(title: const Text('Enter a code')),
      body: ListView(padding: const EdgeInsets.fromLTRB(24, 16, 24, 24), children: [
        const Text('On the PC: PC Remote › Home › Code › Generate a code. Then type it here.\n\n'
            'Or the code from another phone\'s Watch a phone: then this phone shares its screen with it.'),
        const SizedBox(height: 28),
        // Six boxes over one hidden field (paste and the system keyboard work as usual).
        GestureDetector(
          onTap: () => _focus.requestFocus(),
          child: Stack(alignment: Alignment.center, children: [
            Opacity(
              opacity: 0,
              child: TextField(
                controller: _field,
                focusNode: _focus,
                autofocus: true,
                enabled: !_busy,
                keyboardType: TextInputType.number,
                inputFormatters: [FilteringTextInputFormatter.digitsOnly, LengthLimitingTextInputFormatter(6)],
                onChanged: (v) {
                  setState(() => _error = null);
                  if (v.length == 6) _go();
                },
                onSubmitted: (_) => _go(),
              ),
            ),
            IgnorePointer(
              child: Row(mainAxisAlignment: MainAxisAlignment.center, children: [
                for (var i = 0; i < 6; i++) ...[
                  if (i == 3) const SizedBox(width: 14),
                  Container(
                    width: 42,
                    height: 54,
                    margin: const EdgeInsets.symmetric(horizontal: 3),
                    alignment: Alignment.center,
                    decoration: BoxDecoration(
                      color: scheme.surface,
                      borderRadius: BorderRadius.circular(10),
                      border: Border.all(
                        color: i == digits.length && !_busy ? scheme.primary : scheme.outlineVariant,
                        width: i == digits.length && !_busy ? 2 : 1,
                      ),
                    ),
                    child: Text(i < digits.length ? digits[i] : '',
                        style: const TextStyle(fontSize: 24, fontWeight: FontWeight.w600, fontFeatures: [FontFeature.tabularFigures()])),
                  ),
                ],
              ]),
            ),
          ]),
        ),
        const SizedBox(height: 20),
        if (_error != null)
          Text(_error!, textAlign: TextAlign.center, style: TextStyle(color: scheme.error)),
        const SizedBox(height: 20),
        FilledButton.icon(
          onPressed: _busy ? null : _go,
          icon: _busy
              ? const SizedBox(width: 18, height: 18, child: CircularProgressIndicator(strokeWidth: 2))
              : const Icon(Icons.link),
          label: Text(_busy ? 'Looking for the device…' : 'Connect'),
        ),
        const SizedBox(height: 16),
        Text(
          'Needs internet on the phone (Wi-Fi or mobile data). A code works once, for 10 minutes. '
          'The PC asks whether to allow this phone; after that it\'s saved, like after scanning the QR code.',
          textAlign: TextAlign.center,
          style: TextStyle(fontSize: 12, color: scheme.onSurfaceVariant),
        ),
      ]),
    );
  }
}
