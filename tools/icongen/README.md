# Icon generator

Draws the app icons (phone: soft touchpad, PC: dot on a screen) and writes them into the projects:
`pc/PcRemote/Assets/PcRemote.ico` (16-256 px), `PcRemote-256.png`, and the Android launcher icons
(legacy, adaptive foreground and themed monochrome) under `mobile/android/app/src/main/res/mipmap-*`.

```
dotnet run --project tools/icongen -- <repo folder> <preview folder>
```
