# PC Remote protocol (v1)

The phone and PC exchange small JSON objects with a `t` (type) field. The same messages work over both transports.

| Transport | How |
|---|---|
| Wi-Fi | WebSocket `ws://<pc-ip>:47800/ws`. JSON in text frames; screen frames are binary JPEG frames. |
| Bluetooth LE | PC is a GATT peripheral. Service `7f1c0001-5b1e-4c6a-9d3e-2a6f9c1e0000`. Phone writes newline-terminated JSON to RX `…0002…` (chunked to the MTU). PC replies with newline-terminated JSON notifications on TX `…0003…`. INFO `…0004…` (read) returns `{name,id,pw}`. No screen view. |

## Finding PCs

* **Wi-Fi:** the phone broadcasts `PCREMOTE_DISCOVER` to UDP port **47801**. Each PC replies `{"t":"pc","v":1,"name","id","port","pw"}`.
* **Bluetooth:** the phone scans for the service UUID above.
* **QR code:** `pcremote://connect?n=<name>&id=<id>&h=<ip1,ip2>&p=<port>&tk=<pairToken>&bt=<0|1>`
* **Install QR code:** `http://<pc-ip>:47800/install`. This page links to `/download/android` (the APK) or to the iOS App Store / TestFlight link set on the PC.

## Handshake

```
phone → {"t":"hi"}
PC    → {"t":"challenge","v":1,"name","id","pw":bool,"nonce":"<32 hex>"}
phone → {"t":"auth","dev":"Pixel 8", "tk":"<pairToken>"?, "mac":"<hex>"?}
PC    → {"t":"welcome","name","id","screen":bool,"monitors":[{i,w,h,primary}],"w","h"}
     or {"t":"denied","reason"}
```

* With no password set, any `auth` is accepted.
* `key = SHA256("<id>:<password>")` and `mac = HMAC-SHA256(key, nonce)`, both as lowercase hex. The password never leaves the phone. The PC stores only `key`.
* `tk` is the pairing token from the connect QR code. It changes each time PC Remote starts, or when **Make a new code** is clicked.
* Each wrong attempt adds a delay. The PC drops the connection after 5 failures.

## Commands (after `welcome`)

| Message | Meaning |
|---|---|
| `{"t":"m","dx":3.5,"dy":-1}` | Relative mouse move (PC pixels; fractions accumulate) |
| `{"t":"b","b":"l\|r\|m","a":"click\|dbl\|down\|up"}` | Mouse button |
| `{"t":"w","dx":0,"dy":-120}` | Scroll in wheel units (120 = 1 notch; +dy = up, +dx = right) |
| `{"t":"a","x":0.5,"y":0.25}` | Absolute pointer position on the streamed monitor (0..1) |
| `{"t":"txt","v":"héllo 👋"}` | Type Unicode text (`\n` = Enter, `\t` = Tab) |
| `{"t":"k","k":"c","mods":["ctrl"]}` | Press a key with modifiers. Keys: letters, digits, punctuation, `f1`–`f24`, `enter tab esc backspace delete insert space home end pageup pagedown up down left right shift ctrl alt win capslock printscreen menu pause volumeup volumedown mute playpause nexttrack prevtrack stop browserback browserforward` |
| `{"t":"kd","k":"shift"}` / `{"t":"ku",…}` | Hold / release a key |
| `{"t":"scr","on":true,"mon":-1,"w":1280,"q":60,"fps":15}` | Start screen view (`mon` -1 = primary). PC answers `{"t":"scr","on":true,"mon","w","h"}` and then sends binary JPEG frames |
| `{"t":"ack"}` | Frame shown; send the next one. The PC never has more than one frame in flight |
| `{"t":"scr","on":true,…,"vc":["h264"],"vfps":30}` | Ask for H.264 video instead of JPEG (Wi-Fi only; Bluetooth and PCs with video turned off answer `"codec":"jpeg"`). The `scr` answer carries `"codec":"h264"\|"jpeg"`. See *Screen video* below |
| `{"t":"kd","vk":65,"ext":false}` / `{"t":"ku",…}` | Hold / release a key by Windows virtual-key code (`ext` = extended key: arrows, Ins/Del/Home/End/PgUp/PgDn, right Ctrl/Alt, Win…). Used by a PC viewer, which forwards its real keyboard |
| `"ptr":false` in `scr` | Don't draw the mouse pointer into the video (a PC viewer shows its own pointer) |
| `{"t":"kf"}` | Video: the phone's decoder lost track; the next packet is a keyframe |
| `{"t":"scr","on":false}` | Stop screen view |
| `{"t":"xs","on":true,"w":2400,"h":1080}` | Use this phone as an extra monitor (phone size in pixels). PC may answer `{"t":"xs","state":"approve"}` while the user approves the one-time driver install. Then it answers `{"t":"xs","on":true,"dev","w","h","monitors"}`, or `{"t":"xs","on":false,"error"}` |
| `{"t":"xs","on":false}` | Remove the extra monitor. A dropped connection removes it after 30 s, unless the same phone (`pid` in `auth`) turns it on again first |
| `{"t":"scr","on":true,"xs":true,…}` | Stream this phone's extra monitor. `"dev":"\\\\.\\DISPLAY2"` streams a specific monitor by device name |
| `{"t":"wins"}` → `{"t":"wins","list":[{h,title,app,here}]}` | The PC's open windows (`here` = on this phone's screen) |
| `{"t":"movewin","h":"<handle>","to":"back"\|"dev"?,"dev":"\\.\DISPLAY1"?}` → `{"t":"moved","ok","monitors"}` | Move a window to this phone's screen (no `to`), back to where it came from (`to:"back"`), or to a specific PC screen (`to:"dev"` + its device name) |
| PC → `{"t":"focus","text":true\|false}` | Keyboard focus on the PC moved into (or out of) a text field. The phone pops up its keyboard |
| `{"t":"ping"}` → `{"t":"pong"}` | Keep-alive |

Over Bluetooth, screen frames go out on a separate notify characteristic `7f1c0005-…`, each as `"PRF1"` + 4-byte big-endian length + JPEG, starting a fresh notification and split across as many as needed. Pieces are never larger than the MTU the phone reports in `auth` (`"mtu"`), and the phone resyncs on `PRF1` if a piece is lost. The PC caps Bluetooth streams at 720 px wide, quality 35 and 5 fps. `welcome` includes `"slow":true` for Bluetooth, and `"you"` (the phone's address as the PC sees it).
| `{"t":"bye"}` | Disconnect |

## Screen video (H.264)

When the phone sends `"vc":["h264"]` and the link isn't Bluetooth, the PC streams the screen as H.264 (Main profile,
low-latency, hardware encoder when the PC has one — Intel Quick Sync / NVIDIA / AMD through Media Foundation — else
Windows' software encoder). Each binary frame-stream message is one access unit:

```
'V' (0x56) ‖ flags u8 (bit 0 = keyframe) ‖ width u16 BE ‖ height u16 BE ‖ Annex-B access unit (start codes; SPS/PPS before every keyframe)
```

- The first packet, and the one after a `kf` request or a size change, is a keyframe.
- The phone acks every packet with `{"t":"ack"}`; the PC keeps at most 3 unacked and simply doesn't encode
  frames while it waits (no lag build-up). With no acks for 2 s it starts over from a keyframe.
- Frames are only sent when the screen or the pointer changes, at most `vfps` a second; at least one every 2 s.
- If video can't start on the PC, it sends a new `scr` answer with `"codec":"jpeg"` and JPEG frames follow.

## View phone (1.6.0): a phone shows its screen on the PC

On the PC, the eye next to My phone or a trusted phone makes a connect code whose link ends in `&share=1`. The phone that types it connects as usual and, after `welcome`, asks Android to capture the screen, then sends:

- `{t:"pv", on:true, w, h}`: starting. The PC accepts only from a trusted phone (My phone or trusted) it asked within the code's lifetime, once per click; otherwise it answers `{t:"pv", on:false, reason}`.
- Packets on the frame stream (stream 1, phone → PC), the same format as the PC's video: `'V'` ‖ flags (bit 0 = keyframe, SPS/PPS in front) ‖ width u16 BE ‖ height u16 BE ‖ Annex-B access unit. The PC confirms each with `{t:"pvack"}`; the phone keeps at most 3 unconfirmed, skips pictures beyond that and then waits for the next keyframe (it asks its encoder for one).
- `{t:"pvstate", paused, why}`: the phone paused, is picking another app or the entire screen, or Android ended the capture (the connection stays); the PC covers the picture with `why`.
- `{t:"pv", on:false}`: either side stops (the phone's Stop, Android's own stop, or the PC closing the window, with a `reason`).

Wi-Fi and internet only; Bluetooth is too slow for video.

Control (1.7.0): when PC Remote's accessibility service is on on the phone (Settings › Accessibility, once), the phone says `{t:"pvctl", on:true}` (and `on:false` if it's turned off). The PC then sends:

- `{t:"pvin", g:[x, y, x, y, …], ms}`: one finger through the points (0..1 across the phone's screen) in `ms`. One point is a tap (50 ms) or a long press (700 ms). At most 200 points.
- `{t:"pvin", a:"back"|"home"|"recents"|"notifications"}`.

The phone acts on them only while sharing (not paused or picking) and with control on.
## Internet access

Off by default ("Allow access over the internet" in the PC app). When on, the connect QR code also carries
`rk=<link key>` (32 random bytes, base64url). From it:

| | |
|---|---|
| Meeting-point topic | `"pcr" + hex(SHA-256("pcremote-topic\|" ‖ rk))[0..40]` on `https://ntfy.sh` (ntfy-compatible) |
| Message key | `HKDF-SHA256(ikm = rk, salt = none, info = "pcremote-rdv", 32)`; messages are `base64url(nonce12 ‖ AES-256-GCM ciphertext ‖ tag16)`, AAD `"pcremote-rdv-v1"` |
| Auth key | `HKDF-SHA256(rk, info = "pcremote-auth", 32)` |

1. The phone posts `{"t":"knock","id":<random>,"ts":<unix s>}` (sealed) to the topic.
2. The PC (subscribed to the topic; it polls when a proxy holds back the live stream) answers
   `{"t":"offer","re":<knock id>,"ts","addrs":["ws://<public ip>:<router port>/ws","ws://[<ipv6>]:<port>/ws","ws://<lan ip>:<port>/ws"]}`.
   The router port is opened with UPnP (random external port, 1 h lease, renewed); STUN checks the public address.
3. The phone connects to all addresses at once and keeps the first; the normal v2 handshake follows, so the PC's
   identity key is still checked. In `auth` it adds `"rk": hex(HMAC-SHA256(auth key, nonce))`.

**Hole punching** (for routers without UPnP and no IPv6): the knock also carries `"udp":["<public ip:port>","<lan ip:port>"]`
(the phone's UDP socket, its public side learned with STUN) and `"cid":<random u31>`. The PC opens its own UDP socket,
learns its public side with STUN, adds `"udp":[…],"cid"` to the offer, and both sides send `PUNCH` packets to all of
the other's addresses every 100 ms; the first valid `PUNCH`/`PUNCH_OK` marks the hole. The phone races this against
the WebSocket addresses and uses whichever connects first. Over the hole a small reliable layer carries the same
messages as the WebSocket (kind 0 = text before encryption, kind 1 = `'E' ‖ stream ‖ sealed blob`):

```
'P' ‖ type u8 ‖ cid u32 ‖ …
  1 PUNCH / 2 PUNCH_OK  ‖ tag[8] = HMAC-SHA256(auth key, "punch|<cid>")[0..8] ‖ role (0 phone, 1 PC)
  3 DATA                ‖ seq u32 ‖ flags (bit0 first, bit1 last segment) ‖ kind ‖ payload (≤ 1150 B)
  4 ACK                 ‖ next expected seq u32 ‖ bitmap u64 of segments already received after it
  5 PING (every 3 s idle; 20 s of silence closes), 6 CLOSE
```

Lost segments are resent on timeout (RTO from measured round trips) or when three later ones were acked; an AIMD
window (start 32 segments) keeps the sender from flooding the link.

**PC to PC:** "Copy invite link" gives `pcremote://join?n=<name>&id=<pc id>&fp=<identity fingerprint>&rk=<link key>`.
Another PC pastes it under "Control another PC"; it knocks and connects exactly like a phone (its `pid` is
`pc-<its device id>`). The controlled PC shows a "Being controlled by …" bar with Stop while another PC or any
internet connection is in control.

For connections from outside the PC's networks the PC requires a valid `rk` (plus the password if one is set),
asks the person at the PC once per phone, serves only `/ws`, answers `welcome` with `"remote":true,"unlock":"off"`,
and refuses every unlock message and lock-screen input. The meeting point only ever sees sealed messages.

## Connect codes (1.3.6)

Like Windows Quick Assist: the PC shows a 6-digit code (Home › Code › Generate a code); a phone (Enter a code) or
another PC (Control a PC › Or a code) types it. The code only finds the PC: the device then connects with the PC's
Connect link, exactly as after scanning its QR code, and the person at the PC is asked to allow it (every device that
isn't ★ trusted or My phone is). Code: `Services/Remote/ConnectCode.cs`, `mobile/lib/connect_code.dart`.

- Topic on the meeting point (ntfy.sh): `"pcc" + hex(SHA-256("pcremote-code|" + code))[0:40]`.
- The typing side posts (plain JSON) `{"t":"codeknock","id":<random>,"epk":<base64 65-byte P-256 point>,"kind":"phone"|"pc","n":<its name>,"ts":<unix s>}`.
- The PC, while the code is live, answers the first knock (within 120 s of `ts`) with
  `{"t":"codeoffer","re":<id>,"epk":<base64 its fresh P-256 point>,"box":<base64url nonce(12) ‖ AES-256-GCM(json) ‖ tag(16)>}`,
  AAD `pcremote-code-v1`, key = HKDF-SHA256(ECDH x-coordinate, salt = SHA-256(typing side's epk ‖ PC's epk),
  info = `"pcremote-code|" + code`, 32 bytes). The box holds `{"link":"pcremote://connect?…"}` (dotted addresses).
- Then the code is gone (works once); it also ends after 10 minutes, with Hide, or New code.
- Someone reading the meeting point without the code learns nothing from the box. Guessing a live code means posting
  to the right one of a million topics within 10 minutes, and the PC still asks before letting anything in.

## Files, clipboard and sound (PC viewer)

| Message | Meaning |
|---|---|
| `{"t":"file","id","name","size"}` → `{"t":"fack","id","seq":-1}` | Start sending a file (at most 4 GB); saved in `Downloads\PcRemote` (name made safe and unique) |
| `{"t":"fchunk","id","seq","data":<base64 ≤ 48 KB>}` → `{"t":"fack","id","seq"}` | One piece; the sender keeps at most 8 unacknowledged |
| `{"t":"fend","id"}` → `{"t":"fdone","id","ok","path"?,"reason"?}` | Done; incomplete files are deleted (also when the viewer disconnects) |
| `{"t":"clipsub","on":true}` | Share the clipboard: text copied on the PC comes as `{"t":"clip","text"}` |
| `{"t":"clip","text"}` | Text copied on the viewer: put on the PC's clipboard (only while `clipsub` is on; ≤ 1 MB) |
| `{"t":"xsjoin"}` | 1.3.8 "Be its screens" (PC viewers only): answer `{"t":"xsjoin","ct"}`, a secret for this connection's further screens. A further screen signs in on its own connection with `pid` = `<main pid>/<n>` and `ct`; it isn't asked about or counted against the device limit, and ends when the main connection does. Each connection then asks `{"t":"xs","on":true,"w","h"}` (one virtual screen, like a phone's extra screen) and streams it with `scr` + `xs:true`, `ptr:true`. Pause = `xs` off on each (the screens go away there), Resume = `xs` on again |
| `{"t":"xsstate","on","paused","input","screens":[{"n","on"}]}` | 1.4.0: the viewer shows this PC's screens: its monitors by number and which show now, whether its mouse and keyboard work this PC, paused / stopped. The PC's bar menu sends the viewer `{"t":"xsctl","pause":bool}`, `{"t":"xsctl","screen":n,"on":bool}` or `{"t":"xsctl","input":bool}`. Further screens join with `pid` = `<main pid>/<monitor number>` |
| `{"t":"mp","dx","dy"}` | 1.4.0: the viewer's mouse moved by whole pixels (its pointer speed already applied; nothing added here). Buttons, wheel and keys as `b` (with `mods`), `w`, `kd`/`ku` |
| `{"t":"getfiles"}` | 1.3.7: send the files copied on the PC (its clipboard's file list; folders skipped, ≤ 200). Answer `{"t":"getfiles","n","folders","reason"?}` (`n` = 0 with a `reason` when nothing can be sent), then each file as `file`/`fchunk`/`fend` like Send files, then `{"t":"getfiles","done":true,"sent","failed"?}`. The viewer saves the `n` files it asked for without its "receive files?" question. While `clipsub` is on (and the viewer said `recv: ["files"]`), copying files on the PC sends `{"t":"clipfiles","n","folders","names"}` (first 3 names; `n` = 0 when the clipboard moves on) |
| `{"t":"audio","on":true}` | Send the PC's sound: binary frame-stream packets `'A' ‖ Opus` (48 kHz stereo, 20 ms, 96 kbit/s, WASAPI loopback). Not acked |

## Encryption (protocol v2)

Every connection is encrypted, over both Wi‑Fi and Bluetooth. Test vectors: `docs/crypto-test-vectors.json`, made from fixed test keys. Both implementations must reproduce them.

**Keys**
- **PC identity key:** long-term P‑256. `idk` = base64 of its X.509 SubjectPublicKeyInfo DER. Fingerprint `fp` = lowercase hex SHA‑256 of those DER bytes. The connect QR code gains `&fp=<fingerprint>`.
- **Ephemeral keys:** both sides make a new P‑256 key per connection. `epk` = base64 of the 65-byte uncompressed point (`04‖X‖Y`).

**Handshake** (plaintext, the only plaintext after v1):
1. phone → `{"t":"hi","v":2,"epk":"<phoneEpk>"}`
2. PC → the usual `challenge` fields plus `"epk":"<pcEpk>"`, `"idk":"<b64 SPKI>"` and `"hsig":"<b64 DER ECDSA-SHA256 by the identity key over UTF‑8 'pcremote-hs|<phoneEpk b64>|<pcEpk b64>'>"`.
3. The phone verifies `hsig` with `idk`. It then checks `SHA‑256(idk)` against the fingerprint it pinned: from the QR code's `fp`, or saved on first connect. On a mismatch it refuses to connect ("This isn't the PC you paired with").
4. A v1 `hi` (no `epk`) is answered with plaintext `{"t":"denied","code":"update","reason":"Update PC Remote on your phone…"}`, and the connection closes.

**Session keys**
- `shared` = ECDH X coordinate (32 bytes).
- `salt` = SHA‑256(phoneEpk raw 65 bytes ‖ pcEpk raw 65 bytes).
- `okm` = HKDF‑SHA256(ikm = shared, salt, info = "pcremote-v2 keys", 64 bytes).
- `kUp` = okm[0..32] (phone → PC), `kDown` = okm[32..64] (PC → phone).

**Sealing a message:** AES‑256‑GCM.
- **Streams:** `stream` 0 = JSON messages (UTF‑8), stream 1 = screen frames (JPEG). Each direction × stream has its own counter. It starts at 0 and goes up by 1 per message.
- **Nonce** (12 bytes) = `[stream, 0, 0, 0]` ‖ counter as 8-byte big-endian.
- **AAD** = `[dir, stream]`, with dir 1 = phone → PC and 2 = PC → phone.
- **Sealed blob** = counter (8 bytes BE) ‖ ciphertext ‖ 16-byte tag.
- **Receiving:** drop any blob whose counter isn't greater than the last one accepted on that stream (replay protection; gaps are allowed because Bluetooth frames can be lost), or whose tag doesn't verify. Close the connection after 3 bad blobs.

**On the wire**
- **Wi‑Fi:** after the challenge, every WebSocket message is binary: `0x45 ('E')` ‖ stream byte ‖ sealed blob.
- **Bluetooth JSON characteristic:** lines `{"e":"<b64 sealed blob>"}\n` on stream 0.
- **Bluetooth frames characteristic:** `PRF1` ‖ 4-byte BE length ‖ sealed blob on stream 1. The length covers the sealed blob.

`auth` and everything after it travels encrypted.

## Unlock (fingerprint unlock of the locked PC)

Android only for now. The phone keeps an EC P-256 key in the Android Keystore that can sign only right after a strong biometric check (fresh fingerprint for every signature; the key is destroyed by Android if fingerprints are added or removed). The PC trusts the key's public half once the user ticks this phone in PC Remote on the PC. Keys are per phone (`pid` from `auth`) and per PC; the phone's Keystore alias is `pcremote-unlock-<pcId>`.

`welcome` gains two fields (a PC without them is treated as not supporting unlock and the phone hides the feature):

* `"unlock":"off"|"untrusted"|"pending"|"ready"`: `off` = feature not installed/switched off on the PC; `untrusted` = no key for this phone; `pending` = key received, waiting for the user to tick this phone on the PC; `ready` = trusted.
* `"locked":bool` (optional): the PC is at the lock screen right now.

| Message | Meaning |
|---|---|
| `{"t":"unlock_enroll","pub":"<b64>"}` → `{"t":"unlock_enroll","ok":true,"pending":true\|false}` or `{"t":"unlock_enroll","ok":false,"reason":"…"}` | Phone sends its public key: base64 (standard alphabet, padded) of the X.509 SubjectPublicKeyInfo DER (`.NET: ECDsa.ImportSubjectPublicKeyInfo`). Replaces any earlier key from this phone, and an earlier approval of a *different* key no longer counts. `pending:false` only if this exact key was already approved |
| `{"t":"unlock_challenge"}` → `{"t":"unlock_challenge","nonce":"<b64>"}` or `{"t":"unlock_challenge","error":"…","code":"untrusted"?}` | One-time nonce (≥ 32 random bytes, base64). Single use, expires after ~60 s (the user has to touch the sensor in between), only issued to a phone whose key is approved. `code:"untrusted"` tells the phone to offer set-up again |
| `{"t":"unlock","sig":"<b64>"}` → `{"t":"unlock","ok":true}` or `{"t":"unlock","ok":false,"reason":"…","code":"untrusted"?}` | `sig` = base64 of the DER-encoded ECDSA signature (`SHA256withECDSA`; .NET: `VerifyData(data, sig, SHA256, DSASignatureFormat.Rfc3279DerSequence)`) over the UTF-8 bytes of `pcremote-unlock|<pcId>|<nonceB64>`, where `pcId` is the PC's `id` from `challenge`/`welcome` and `nonceB64` is the nonce string exactly as sent. The phone waits up to 30 s for the answer. `reason` is shown to the user as-is |
| `{"t":"unlock_remove"}` → `{"t":"unlock_remove","ok":true}` | Forget this phone's key. The phone deletes its own key first and doesn't depend on the answer |
| PC → `{"t":"locked","on":true\|false}` | Sent to every connected phone when the PC locks or unlocks. While `on`, the phone shows an **Unlock PC** button |
| PC → `{"t":"unlock_status","unlock":"off"\|"untrusted"\|"pending"\|"ready"}` | Optional: sent when this phone's status changes while it is connected (e.g. the user ticks it on the PC), so the phone needn't reconnect to notice |

Phone error handling (no message to the PC): fingerprint prompt cancelled → nothing shown; no fingerprint enrolled / sensor locked out → message; key invalidated (fingerprints changed) or key missing → phone deletes the key, treats status as `untrusted` and offers set-up again (a new `unlock_enroll` with a new key, which needs a fresh tick on the PC).

### Inside the PC

The PC side is the PC Remote app, the `PcRemoteUnlock` Windows service (SYSTEM) and a lock-screen credential provider (`pc/PcRemote.CredentialProvider`). The app talks to the service over `\.\pipe\PcRemoteUnlock.App` (one JSON line per request: `status`, `set_password`, `trust`, `untrust`, `challenge`, `approve`, `remove`). After a valid approval, the service hands the account to the lock-screen tile over the SYSTEM-only `\.\pipe\PcRemoteUnlock.CP`, as `APPROVED	<user>	<domain>	<password>	<phone name>`.

## Watch a phone (phone to phone, phone app 1.6.0)

The watching phone plays the PC's part for one connection, so the sharing phone uses its View phone steps unchanged
(`mobile/lib/peer_watch.dart`). Same Wi-Fi, or over the internet since phone app 1.6.12.

- The watching phone listens (WebSocket `/ws`, a free port, IPv4 and IPv6) and holds a 6-digit code on the meeting point like the PC
  does (`codeknock` → `codeoffer`). The sealed link is `pcremote://connect?n&id=ph-<phoneId>&fp&tk&via=wifi&h&p&rk&share=1&peer=phone`
  (`h`/`p` only when it has a Wi-Fi address).
- Over the internet (1.6.12): `rk` is a link key made for this session. The sharing phone knocks with it exactly as it does
  for a PC ("Internet access"); the watching phone answers with `addrs` (its public IPv6 addresses, then its Wi-Fi ones)
  and, for the knock's `udp`/`cid`, its own UDP socket (STUN) in `udp`, and punches as role 1. The sharing phone uses
  whichever connects first. No router port is opened. It doesn't check the `rk` proof in `auth`; the one-time `tk` decides.
- `fp`: a signing key made for this session; the sharing phone pins it. `tk`: a one-time token, required in `auth`
  (`challenge` says `pw: true`). A wrong token gets `{t:"denied", code:"busy", reason}`. One phone only.
- Then the View phone messages: `pv`, `pvstate`, frames on the frame stream, `pvack`. `{t:"pv", on:false, reason}` from
  the watching phone when it stops; `ping` → `pong`.
- The sharing phone doesn't save an `id` starting with `ph-` as a PC.
