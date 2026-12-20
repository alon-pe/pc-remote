# PC-side test scripts (Node 20+)

Simulated phones that talk to a running PC Remote over the encrypted protocol (`securews.mjs` does the v2 handshake and AES-GCM).
Start the test copy with `PCREMOTE_TEST_DATA=<empty folder>` so it uses its own settings, never the real ones (devices seen, saved PCs, password).
Since 1.2.14 every device that isn't ג˜… trusted or My phone is asked about on the PC: also start it with `PCREMOTE_TEST_APPROVE=yes` (answers "Allow this time"; `trust`, `no` and `first` = yes once, then no) or the scripts wait for a click.
Run them against a **test copy** of PC Remote, not one your real phone is using; the connection-limit tests compete for the same slot.

| Script | Needs | Checks |
|---|---|---|
| `smoke.mjs`, `smoke2.mjs` | PC Remote running | HTTP/install page, discovery, sign-in, input, screen frames, monitors, window list |
| `video.mjs` | PC Remote running | H.264 screen video: keyframe with SPS/PPS first, packet format, flow control (holds back without acks), keyframe on `kf`, JPEG for phones that don't ask for video |
| `phoneview.mjs <log file>` | test copy with `PCREMOTE_TEST_DATA`, `PCREMOTE_TEST_APPROVE=trust`, `PCREMOTE_TEST_PHONEVIEW=pv-phone-1` | View phone: only the asked-for trusted phone may share, once; every packet confirmed; log lines |
| `approve.mjs <data folder>` | PC Remote started with `PCREMOTE_TEST_DATA=<data folder>` and `PCREMOTE_TEST_APPROVE=first` | 1.2.14: an unknown device is asked about (`asking`), allowed once, reconnects within 10 minutes without asking, another unknown one is refused, ג˜… trusted and My phone connect without asking |
| `internet.mjs` | PC Remote started with the test switches listed at the top of the file (no router changes) | knock on ntfy.sh and get the PC's addresses back, link-key proof required from the internet, no unlocking over the internet, `/info` hidden |
| `mobile/test/internet_e2e_test.dart` | same as `internet.mjs`; run with `PCREMOTE_E2E=1` (optional `PCREMOTE_E2E_DROP=0.15`) | the phone's own code: knock, UDP hole punch, sign-in and H.264 video through the hole, optionally with packet loss |
| `PcRemote.exe --viewer-test [report] [host] [port]` | PC Remote running (here or on another PC) | the PC viewer's code without its window: client handshake, sign-in, H.264 decode, absolute pointer move, keys by virtual-key code, a 1.2 MB file saved intact (then deleted), sound (plays silence so loopback capture runs). Host `remote:<key>` / `remoteudp:<key>` goes over the internet path (start PC Remote with the `internet.mjs` switches) |
| `PcRemote.exe --video-test [report] [maxWidth]` | nothing | screen grab → H.264 encode → decode on this PC, with timings and the last decoded picture as a PNG |
| `crypto-neg.mjs` | PC Remote running | old phones refused, plaintext ignored, replay/tamper dropped, PC key stable |
| `limit.mjs`, `idle.mjs` | PC Remote running, nothing else connected (`limit.mjs`: with `PCREMOTE_TEST_DATA=<empty folder>` and `PCREMOTE_TEST_APPROVE=trust`) | connection limit, same-phone replacement, 5-minute idle takeover (`idle.mjs` takes ~5.5 min) |
| `links.mjs <path-to-PcRemote.exe>` | nothing running | 1.2.8: invite address matches the phone's; pcremote:// and web links read, others refused |
| `linkkey.mjs trust\|yes` | PC Remote started with `PCREMOTE_TEST_DATA=<empty folder>`, `PCREMOTE_TEST_REMOTE_KEY=<internet.mjs key>`, `PCREMOTE_TEST_NO_UPNP=1` and `PCREMOTE_TEST_APPROVE=trust` or `yes` | 1.2.16: a trusted device gets the internet link key in `welcome`; one allowed this time doesn't |
| `busy-ask.mjs trust\|first` | PC Remote started with `PCREMOTE_TEST_DATA=<empty folder>` and `PCREMOTE_TEST_APPROVE=trust` or `first`, nothing else connected | 1.3.6: with the device limit reached a new device is still asked about, and the question says who Allow disconnects (the one connected longest); Allow disconnects it, Don't allow keeps it; a ★ trusted device (not asked) is refused as busy |
| `stuck-keys.mjs` | PC Remote on this PC with `PCREMOTE_TEST_DATA=<empty folder>` and `PCREMOTE_TEST_APPROVE=yes` | 1.3.6: a key a PC viewer holds (left Shift) is let go by its next click when the click says it isn't held, kept when it is, and let go when the viewer disconnects |
| `code.mjs` | PC Remote started with `PCREMOTE_TEST_DATA=<empty folder>`, `PCREMOTE_TEST_CODE=482915` and `PCREMOTE_TEST_APPROVE=yes` | 1.3.6: a wrong code gets no answer; the right one gives the Connect link (sealed), only once; connecting with it asks on the PC. Also `PcRemote.exe --code-join-test <code> <out.txt>` (the PC typing a code) and `PCREMOTE_E2E_CODE=<code> flutter test test/connect_code_test.dart` (the phone's code) |
| `friends.mjs <data folder>` | PC Remote started with `PCREMOTE_TEST_DATA=<data folder>` and `PCREMOTE_TEST_FRIEND_APPROVE=yes` | 1.2.9: friend requests, ask-to-connect, saved friend |
| `phone-files.mjs` | PC Remote with `PCREMOTE_TEST_FILES_APPROVE=yes` | 1.2.12: a phone sends a file; saved intact in Documents\PcRemote (then deleted) |
| `locks.mjs` | PC Remote running | 1.0.10: welcome lists `settings` and Num Lock; pressing Num Lock is broadcast (pressed twice, ends as it was); unknown Settings pages ignored |
| `smoke3.mjs` | PC Remote + virtual display driver | extra screen portrait/landscape |
| `unlock-test.mjs` | `PcRemote.exe --unlock-console <store.json>` | unlock service: trust, challenges, signatures, replay, rate limit |
| `unlock-e2e.mjs` | the console service above **and** PC Remote started with `PCREMOTE_UNLOCK_TEST=1` and `PCREMOTE_TEST_DATA=<folder>` (the switch only works in test copies) | phone → app → service → lock-screen tile |
| `lockinput-test.mjs <path-to-PcRemote.exe>` | the console service | lock-screen input helper (moves the mouse pointer 40 px and back; 1.5.2: absolute pointer, lock-screen picture only while locked and on) |
| `lockview.mjs <path-to-PcRemote.exe> <empty data folder>` | the console service, nothing on port 47800 (it starts its own PC Remote) | 1.5.2: signing in to a locked PC from another device: welcome says locked, the screen streams from the lock-screen helper, the viewer's pointer goes only to the lock screen |
