# PC Remote

Use your phone or tablet to control your own Windows PC over **Wi-Fi**, **Bluetooth** or **the internet**. The phone works as a touchpad and keyboard, and it can show the PC's screen live. The PC can also show (and, if you allow it, control) a phone's screen, and one phone can watch another.

## Download

Get the latest version from the **[Releases page](../../releases/latest)**:

- **PcRemote-Setup.exe**: installer for Windows 10/11. Installs for your account (no admin needed), adds Start menu and desktop shortcuts, can start with Windows, and uninstalls from Settings → Apps.
- **PcRemote.exe**: the same app as a portable single file. Just run it.
- **PcRemote.apk**: the Android app. Or scan **Get the app** in the PC app with your phone.

The exe isn't code-signed, so Windows SmartScreen may say "Windows protected your PC". Click **More info → Run anyway**.

## What it can do, and how you stay in control

PC Remote is a remote-control app, so it uses strong permissions. It's built for your own devices, and every one of them needs your OK:

* **A phone controls a PC only after the person at that PC allows it** (a prompt on the PC, or a phone already marked trusted there). The PC shows who is connected and can disconnect any device or remove it from trusted at any time. Nothing connects silently.
* **Connections are encrypted end to end** (see Security notes). Codes and QR codes work once or can be replaced at any time.
* **Showing a phone's screen** (View phone, Watch a phone) always goes through Android's own "Start recording or casting?" prompt, and Android shows a screen-sharing icon and a notification with Stop for the whole time.
* **Controlling a phone** uses an Android accessibility service that you turn on yourself in Settings › Accessibility. It only taps, swipes and presses Back / Home / Recent apps / Notifications; it can't read the screen's content. It acts only while that phone is sharing its screen with you, and you can turn it off at any time.
* **Using this PC's keyboard and mouse on another PC** reads keys and mouse input while that mode is on, only to send them to the other PC. Nothing is stored or logged; a shortcut (Ctrl+Alt+Shift+M) hands them back.
* **Unlock with phone** is optional, needs an admin prompt to set up, stores the Windows password encrypted so only Windows (SYSTEM) can read it, and refuses company-managed PCs by default.
* **Start with Windows** and **Always run as administrator** (a sign-in task in Task Scheduler and a firewall rule; one admin prompt) are settings you turn on. Turning them off or uninstalling removes them, and the unlock parts too.
* **No accounts, no tracking, no data collected.** Internet connections meet through a public message relay (ntfy.sh) only to exchange encrypted connection details; the app's traffic itself goes directly between your devices.

```
pc/PcRemote/   Windows app (.NET 8, WPF)
mobile/        Phone/tablet app (Flutter, Android + iOS)
docs/PROTOCOL.md   The messages the two apps exchange
```

## Windows app

* Set the **PC name** and an optional **password**.
* **Connect a phone QR code.** Scanning it in the app connects the phone without typing an IP or password.
* **Get the app QR code.** Scanning it with the phone camera opens an install page served by the PC. Android gets the APK from there. iOS gets your App Store / TestFlight link.
* Lists connected devices and lets you disconnect them. Closing the window keeps the app running in the tray.
* Wi-Fi uses a WebSocket on TCP **47800**. Discovery uses UDP **47801**. Bluetooth uses a BLE GATT service (needs a Bluetooth adapter that supports the LE peripheral role, which most modern laptops have).

**To run it:** double-click `dist\PcRemote.exe`. It's a single self-contained file that needs nothing else installed, so you can copy it to any Windows 10/11 PC.

**To rebuild it** (needs the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)), run `publish.cmd`. If the Android app has been built (`mobile\build\app\outputs\flutter-apk\app-release.apk`), it gets embedded in the exe, so the **Get the app** QR code works with just that one file.

The **Connect a phone** card has a **Wi-Fi / Bluetooth** switch. Each option shows a different QR code. The Wi-Fi code contains the PC's IP addresses. With the Bluetooth code, the phone finds this PC nearby by its id.

The first time it runs, Windows Firewall asks whether to allow PC Remote. Allow it on **private networks**, or phones won't be able to reach it.

## Mobile app

* Finds PCs automatically on the same Wi-Fi and over Bluetooth. You can also connect with a 6-digit **code** shown on the PC, **Scan QR**, a pasted link, or the IP address.
* **From anywhere:** with **Access from anywhere** on in the PC app, a phone that connected once can reach the PC from other networks (encrypted, and only phones the PC gave its link key to).
* **View phone:** the PC sees a trusted phone's screen (Android asks first; entire screen or one app). With control turned on, the PC can tap, swipe and use Back / Home / Recent apps.
* **Watch a phone:** one phone watches another phone's screen with a one-time code (watching only), on the same Wi-Fi or over the internet. Over the internet the two phones connect directly (IPv6 or UDP hole punching); some mobile and work networks block that.
* **Share the app:** a phone gives PC Remote to another phone, with a QR code on the same Wi-Fi or Android's share menu.
* **Touchpad:** tap to click, tap then drag to drag, two fingers to scroll, two-finger tap for right click, three-finger tap for middle click. It also has Left and Right buttons.
* **Keyboard:** typing on the phone's own keyboard goes straight to the PC. That works for any language, emoji and voice typing. It also has sticky Ctrl/Alt/Shift/Win keys and panels for arrows and navigation keys, shortcuts (copy, paste, Alt+Tab, Task Manager…), F1–F12 and media keys. A "write first, then send" mode helps with IME languages and long text.
* **Screen:** live view of any monitor, with pinch to zoom. Tap to click there, long-press to right-click. Three quality presets. Wi-Fi only.
* Remembers PCs. After you enter the password once, it isn't asked again.
* **Extra screen:** turn it on and the PC gets another monitor that shows on the phone (Wi‑Fi only). Move windows onto it by dragging, with **Ctrl+Alt+P** on the PC (sends the active window there and back), from the tray menu, or with **Move windows** on the phone (it also sends windows from the phone back to any PC screen). On the phone screen: tap = click, long‑press = right‑click, drag = drag, two fingers = scroll. It stays while you use the other tabs. Turning it off or leaving the PC removes it at once. If the app is closed or the connection drops, the screen is removed after 30 seconds (so a quick reconnect keeps your windows where they are), and Windows moves its windows back to the PC screens.
  The first time, the PC installs the free, signed **Parsec Virtual Display Driver** (downloaded from Parsec and checked for Parsec's signature; one Windows admin prompt). That driver also removes the screen automatically if PC Remote crashes.

### First-time setup

Install [Flutter](https://docs.flutter.dev/get-started/install/windows) and Android Studio (for the Android SDK). Then generate the platform projects once. The permissions files already in `android/` and `ios/` are kept, because `flutter create` doesn't overwrite existing files.

```bash
cd mobile
flutter create . --org com.pcremote --project-name pc_remote --platforms android,ios
flutter pub get
```

flutter_blue_plus needs Android `minSdk` 21 or higher. If the build complains, set `minSdk = 21` in `android/app/build.gradle(.kts)`.

### Run / build

```bash
flutter run                      # on a connected phone
flutter build apk --release      # -> build/app/outputs/flutter-apk/app-release.apk (arm64 phones only)
```

To let phones install the app from the PC's **Get the app** QR code, copy the APK to `pc/PcRemote/mobile/PcRemote.apk` before building or publishing the Windows app. You can also put it in a `mobile` folder next to `PcRemote.exe`.

**iOS** needs a Mac with Xcode to build. iPhones can't install apps from a web link, so publish through TestFlight or the App Store and paste that link under **Advanced → iPhone / iPad install link** in the Windows app. Also note that automatic Wi-Fi discovery on iOS uses a UDP broadcast, which requires Apple's multicast networking entitlement. Without it, iPhones connect with the QR code, by IP address, or over Bluetooth.

## Unlock with phone (fingerprint)

Unlock the **locked** PC from a trusted Android phone with its fingerprint. Under **Unlock with phone** in the PC app:
1. Click **Set up** (one Windows admin prompt). This installs a small background service and a "PC Remote" option on the lock screen.
2. Enter your Windows account **password**. A PIN can't be used. It's stored encrypted so only Windows (SYSTEM) can read it.
3. On the phone, tap the PC name ▸ **Set up fingerprint unlock**. Then tick the phone on the PC.
4. Lock the PC. On the phone, tap **Unlock PC** and touch the fingerprint sensor.

The phone's private key never leaves its secure hardware, and the password never leaves the PC. Each unlock is a fresh, single-use, fingerprint-signed request. Company-managed PCs (domain, Azure AD or MDM) are blocked by default, with a deliberate override. The first version unlocks a locked session; it doesn't do the first sign-in after a restart.

## Typing on the lock screen from the phone

Optional, off by default. Under **Unlock with phone**, tick **Allow controlling the lock screen from the phone**. While you're signed in and the PC is locked, the phone's touchpad and keyboard then work on the PIN/password prompt. Behind the scenes, the unlock service (SYSTEM) starts a small helper on the lock screen's protected desktop, which performs the phone's input there. The helper stops when the PC unlocks, so it never runs while you're using the PC. It needs the same one-time **Set up** as fingerprint unlock, works only over the encrypted connection, and doesn't cover the first sign-in after a restart.

## Security notes

* Passwords are never sent. The phone proves it knows the password with an HMAC over a random challenge. The PC stores only a salted hash.
* Scanning the connect QR code grants access, the same as knowing the password. Click **Make a new code** to stop old codes from working.
* Every connection (Wi‑Fi and Bluetooth) is encrypted: a fresh P‑256 key exchange per connection, then AES‑256‑GCM. The PC proves its identity with a long-term key; the phone pins it (from the QR code, or on first connect) and warns if it ever changes. See `docs/PROTOCOL.md`.
* Windows blocks injected input into elevated (admin) windows and the lock screen / UAC prompts unless PC Remote itself runs as administrator.

## Updates and releases

* **The PC app** checks the latest GitHub release a minute after it starts and then once a day. When there's a newer version, an **Update to x.y.z** button appears at the top; it downloads the installer, checks it, and restarts PC Remote on the new version (settings and trusted phones stay). The tray menu also has **Check for updates**.
* **The phone app** checks when it opens and shows **PC Remote x.y.z is available** at the top of the main page. **Update** downloads the new app and opens Android's own "update this app?" screen.
* Every release includes `latest.json`, signed with the release key. The PC app checks that signature and the installer's checksum, so a changed file is refused. On the phone, Android itself refuses an update that isn't signed with the same key as the installed app.

**Making a release** (maintainers): run `tools\make-release-key.ps1` once (it asks for a password and creates the signing key outside the project; back it up, because without it phones can't update). Then for each release: raise the versions in `pc/PcRemote/PcRemote.csproj` and `mobile/pubspec.yaml`, run `release.cmd`, and attach the four files from `dist\release-<version>` to a new GitHub release, keeping their names.

