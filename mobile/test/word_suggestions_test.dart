import 'package:flutter_test/flutter_test.dart';
import 'package:pc_remote/widgets/keyboard_panel.dart';

// Word suggestions while typing straight to the PC: what the phone sends when the keyboard changes the field.
void main() {
  const s = '​​​​';

  test('typing a letter sends just that letter and keeps the word', () {
    final d = wordDiff(s, 'hel', '${s}helo')!;
    expect((d.backspaces, d.insert, d.word), (0, 'o', 'helo'));
  });

  test('no change sends nothing', () {
    expect(wordDiff(s, 'hel', '${s}hel'), isNull);
  });

  test('a picked suggestion replaces only what differs', () {
    final d = wordDiff(s, 'helo', '${s}hello')!;
    expect((d.backspaces, d.insert, d.word), (1, 'lo', 'hello'));
  });

  test('autocorrect on space: the fix and the space, then the word ends', () {
    final d = wordDiff(s, 'teh', '${s}the ')!;
    expect((d.backspaces, d.insert, d.word), (2, 'he ', null));
  });

  test('a whole different word swapped in', () {
    final d = wordDiff(s, 'wrd', '${s}word')!;
    expect((d.backspaces, d.insert, d.word), (2, 'ord', 'word'));
  });

  test('backspace inside the word', () {
    final d = wordDiff(s, 'cat', '${s}ca')!;
    expect((d.backspaces, d.insert, d.word), (1, '', 'ca'));
  });

  test('backspace past the word (into the sentinel) deletes on the PC and starts over', () {
    final d = wordDiff(s, '', s.substring(1))!;
    expect((d.backspaces, d.insert, d.word), (1, '', null));
  });

  test('Enter ends the word', () {
    final d = wordDiff(s, 'hi', '${s}hi\n')!;
    expect((d.backspaces, d.insert, d.word), (0, '\n', null));
  });

  test('a very long run without spaces is let go', () {
    final long = 'a' * 41;
    expect(wordDiff(s, long.substring(1), '$s$long')!.word, isNull);
  });
}
