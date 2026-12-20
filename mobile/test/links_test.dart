import 'package:flutter_test/flutter_test.dart';
import 'package:pc_remote/links.dart';
import 'package:pc_remote/models.dart';
import 'package:pc_remote/remote_link.dart';

void main() {
  const rk = 'WlpaWlpaWlpaWlpaWlpaWlpaWlpaWlpaWlpaWlpaWlo';

  test('links: pcremote:// opens; web links do not', () {
    expect(Links.normalize('pcremote://join?n=A&id=1'), 'pcremote://join?n=A&id=1');
    expect(Links.normalize('https://example.com/#connect?n=A&id=1'), isNull);
  });

  test('an invite link (join) gives a PC reached over the internet', () {
    final pc = PcEntry.fromQr('pcremote://join?n=DESKTOP-1&id=0123456789ab&fp=0a4c&rk=$rk')!;
    expect(pc.id, '0123456789ab');
    expect(pc.name, 'DESKTOP-1');
    expect(pc.remoteKey, rk);
    expect(pc.hosts, isEmpty);
    expect(pc.fingerprint, '0a4c');
  });

  test('sharing a PC: no pairing token, round-trips', () {
    final pc = PcEntry(id: 'abc123', name: 'Desk PC', hosts: ['192.168.1.5'], port: 47800, token: 'secret', fingerprint: 'ff', remoteKey: rk);
    final link = Links.shareLinkFor(pc)!;
    expect(link, startsWith('pcremote://'));
    expect(link, isNot(contains('secret')));
    final back = PcEntry.fromQr(link)!;
    expect(back.id, 'abc123');
    expect(back.name, 'Desk PC');
    expect(back.hosts, ['192.168.1.5']);
    expect(back.remoteKey, rk);
    expect(back.token, isNull);
    // Nothing to share for a PC known only by Bluetooth.
    expect(Links.shareLinkFor(PcEntry(id: 'ble:1', name: 'x')), isNull);
  });

  test('invite address matches the PC (RemoteAccess.InviteTopicFor)', () {
    // sha256("pcremote-invite|" + key + "|phone-1"), first 40 hex digits (computed with Node; the PC test checks the same).
    expect(RemoteLink(rk).inviteTopic('phone-1'), 'pcraf677c727b67012c0c067fb393961b02ed467be2');
  });

  test('Paste a link: finds the link inside a pasted message', () {
    const join = 'pcremote://join?n=DESKTOP-1&id=0123456789ab&rk=WlpaWlpaWlpaWlpaWlpaWlpaWlpaWlpaWlpaWlpaWlo';
    expect(Links.findIn('Control DESKTOP-1 with PC Remote: $join\n\nClick the link.'), join);
    expect(Links.findIn('Here: pcremote://join?n=A&id=1.'), 'pcremote://join?n=A&id=1');
    expect(Links.findIn('(pcremote://connect?n=B&id=2)'), 'pcremote://connect?n=B&id=2');
    expect(Links.findIn('nothing here https://example.com/#join?n=A'), isNull);
    expect(Links.findIn(''), isNull);
    final pc = PcEntry.fromQr(Links.findIn('Control it: $join')!)!;
    expect(pc.id, '0123456789ab');
  });
}
