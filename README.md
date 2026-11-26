# AudioBridge

Hear your **PC in the headphones connected to your phone**, or your **phone on your PC's speakers**.
Works over Wi‑Fi (or USB tethering). The audio is encrypted. No drivers, no accounts, no server.

Two apps, one for Windows and one for Android, with the same two buttons:

| Button | What you hear | Where |
|---|---|---|
| **PC sound → Phone** | everything the PC plays | in the phone's headphones (Galaxy Buds etc.) |
| **Phone sound → PC** | the phone's music, videos, games | on the PC's speakers |

## Download

From the [latest release](https://github.com/Stastyle/AudioBridge/releases/latest):

- **Windows:** [`AudioBridge.exe`](https://github.com/Stastyle/AudioBridge/releases/latest/download/AudioBridge.exe) —
  one file, nothing to install. Windows 10/11, 64-bit.
- **Android:** [`AudioBridge.apk`](https://github.com/Stastyle/AudioBridge/releases/latest/download/AudioBridge.apk) —
  Android 10 or newer. Open this page on the phone and download it there, or download it on the
  PC and copy it over, then open it to install (Android asks you to allow installing from that
  browser or file manager). The Windows app has a **Get the phone app** link to the same place.

Both apps must be the same version.

## How to use it

1. Put the PC and the phone on the same Wi‑Fi and open AudioBridge on both.
2. **Pair them, once.** On the phone tap **Pair with a PC**: it shows a 6-digit code. Type the
   code in the Windows app and click **Pair**.
3. Choose **PC sound → Phone** or **Phone sound → PC** on *either* device. The other one switches
   by itself. **Stop** on either one stops both.

The status line at the top of each app always says what is happening and what to do next.

Good to know:

- **The other device follows only while AudioBridge is open on it.** The PC app can sit in the
  tray. The phone app has to be on screen, or already playing or sending; Android does not let
  an idle app listen in the background. If the phone isn't following, open the app on it.
- **Phone sound → PC needs one tap on the phone every time.** Android asks whether AudioBridge
  may "record or cast your screen" before each capture, even when you chose the direction on the
  PC. That prompt is the only way Android lets an app pick up the phone's sound. AudioBridge
  takes the sound only: no screen, no microphone. Phone calls, and apps that forbid capture, are
  not sent.
- **PC sound → Phone:** the PC's own speakers are muted while it plays on the phone (untick the
  checkbox to keep them on). Volume: the slider in the PC app, or the phone's volume keys.
  Choose where it plays on the phone under **Play through**.
- **Closing the PC window while sound is playing keeps it playing.** The icon stays in the tray,
  next to the clock; its colour shows the state (grey idle, orange waiting, green playing).
  Closing the window while nothing is playing exits.
- The first time the PC waits for the phone, Windows may ask about the firewall: choose **Allow**.

### Several people on the same network

Pairing is what makes AudioBridge safe to use in an office where others use it too:

- A PC only ever sends to, and accepts sound from, the phone it is paired with, and the other
  way round. Everyone else's devices are ignored, and their connection attempts are refused
  without interrupting what is playing.
- The pairing code picks the phone: if several phones are showing codes at the same moment, the
  PC pairs with the one whose code you typed.
- Only your paired device can change your direction or stop you.
- A PC is paired with one phone at a time (**Connection details → Pair a different phone**). A
  phone can be paired with several PCs (**Pair with another PC**), for example home and office.

### If they don't find each other

Guest Wi‑Fi networks and some routers stop devices from seeing each other's announcements, and a
VPN on the PC can get in the way. Typing an address usually still works:

- *Pairing:* the phone shows its address under the code. Type it into **Phone address** under
  **Connection details** on the PC, then click **Pair** again.
- *PC sound → Phone:* the phone shows its address while it waits; same field on the PC.
- *Phone sound → PC:* the PC shows its address next to **This PC** under **Connection details**.
  Type it into **PC address** on the phone.

## Delay

Measured with a YouTube audio/video sync test:

| Direction | Delay |
|---|---|
| Phone sound → PC | not noticeable |
| PC sound → Phone, phone speaker or wired headphones | about 0.2–0.3 s |
| PC sound → Phone, Bluetooth earbuds (Galaxy Buds) | about 0.5 s |

The difference between the last two rows is the Bluetooth link from the phone to the earbuds,
which AudioBridge does not control. Through Bluetooth it is fine for music, but lips are visibly
out of sync in video. For video, use wired headphones on the phone, or delay the picture in a
player that can (VLC: *Tools → Track synchronization*).

AudioBridge's own share is about 0.1 s and cannot shrink much: on the Wi‑Fi it was measured on,
packets regularly arrive up to 50 ms apart, and a smaller buffer would crackle.

After the PC has been silent for a minute, the link to the phone is allowed to sleep (this saves
the earbuds' battery). The first second of the next sound can then be cut off while it wakes up.

## Security and privacy

- Audio goes directly between your two devices on the local network. There is no server and the
  apps make no internet connections. See [PRIVACY.md](PRIVACY.md).
- Every connection is encrypted (X25519, AES‑256‑GCM) and is only accepted from the paired
  device, which has to prove it holds the pairing key. Details: [protocol.md](protocol.md).
- While waiting, each app announces itself on the local network (a random device ID, and during
  pairing the device's name). Other devices on the same network can see that AudioBridge is
  running, but not hear anything or control it.
- The pairing code protects against the wrong device, not against a determined attacker who is
  already intercepting your network traffic during the few seconds of pairing (see protocol.md).
  Pair on a network you trust.
- The pairing key is stored in the phone app's private storage, and on the PC encrypted for your
  Windows user account, in `%AppData%\AudioBridge\settings.json`.

## Building

### Windows

Needs the .NET 8 SDK.

```powershell
cd Windows\AudioBridge
dotnet publish -c Release
```

Result: `bin\Release\net8.0-windows\win-x64\publish\AudioBridge.exe` (self-contained, single file).

### Android

Needs Android Studio (or the Android SDK with platform 34) and `Android/local.properties`
pointing at the SDK (`sdk.dir=...`; Android Studio writes it when you open the project).

```powershell
cd Android
.\gradlew.bat assembleDebug
```

Result: `app\build\outputs\apk\debug\app-debug.apk`. Install it with `adb install -r`.

Use JDK 17 or 21 for Gradle (`JAVA_HOME`); the JDK bundled with the newest Android Studio is too
new for this project's Gradle 8.9.

If Gradle stops immediately with `Unable to establish loopback connection` (seen with JDK 21 on
Windows Insider builds), make Java fall back to ordinary TCP by pointing it at a folder that
does not exist, then build again:

```powershell
$env:JAVA_TOOL_OPTIONS = '-Djdk.net.unixdomain.tmpdir=Q:/no-such-dir'
```

The APK in the releases is this debug build. A debug build can only be updated by another build
signed with the same debug key, so installing an APK built on a different PC needs the old one
uninstalled first. The signed, minified build for Google Play is described in
[docs/play-store.md](docs/play-store.md); it has not been uploaded yet.

## What has been tested

Version 1.1 (November 2026), on one Windows 11 PC and one Galaxy Z Fold (Android 17) on 5 GHz Wi‑Fi:

- **Pairing:** a wrong code is refused; the right code pairs; the pairing survives restarts.
- **Both directions** connect, encrypted, and were listened to (see Delay).
- **Following:** choosing a direction or Stop on the phone moves the PC, and the other way
  round, including while the phone app is in the background during a session.
- **Strangers:** a device with its own ID, and a device using the real PC's ID without the
  pairing key, were both refused by the phone while a stream was playing, and the stream carried
  on. Forged "stop" and "switch direction" messages were ignored.
- **Keep-awake:** after sound stops the stream stays up for a minute and then stops; sound that
  returns within the minute is not clipped.

Not tested: more than one pair on the same network at the same time (the protections above were
tested with a simulated stranger, not with a second real pair); a phone paired with two PCs;
the "pair again" offer that appears on the PC when its phone has forgotten it; Android versions
other than 17; the minified Play build on a device.

## How it works

- 48 kHz, 16‑bit, stereo PCM in 10 ms packets over TCP port 12345, after a handshake that both
  authenticates the paired device and sets up the encryption.
- Pairing over TCP port 12346; "which direction am I in" messages over UDP port 12344.
  All of it is specified in [protocol.md](protocol.md).
- **Windows:** WASAPI loopback capture and WASAPI playback through direct COM interop (no audio
  libraries). X25519 is implemented in the app, because this .NET/Windows combination does not
  offer it.
- **Android:** a foreground service owns the session, so it keeps running with the screen off.
  Playback goes through an `AudioTrack` with media attributes (so it follows your headphones);
  capture uses `MediaProjection` + `AudioPlaybackCapture`.

## Project layout

```
Windows/AudioBridge/      C# WinForms app
  Form1.cs                the window and tray icon (all UI state lives here)
  Sender.cs               PC sound → Phone  (capture, connect, encrypt, keep-awake)
  Receiver.cs             Phone sound → PC  (listen, decrypt, play)
  Pairing.cs              pairing, and the handshake that opens every connection
  Discovery.cs            UDP messages: direction following, pairing beacons
  WasapiLoopback.cs       capture what the PC plays
  WasapiPlayback.cs       play the phone's sound
  Protocol.cs, X25519.cs  packet format and crypto
  Settings.cs             remembered settings (%AppData%\AudioBridge\settings.json)

Android/app/src/main/java/com/audiobridge/
  MainActivity.kt         the screen
  AudioBridgeService.kt   owns the session, direction following, notification
  Receiver.kt             PC sound → Phone  (listen, decrypt, play)
  Sender.kt               Phone sound → PC  (capture, connect, encrypt)
  Pairing.kt              pairing, the connection handshake, paired PCs
  Protocol.kt, X25519.java  packet format and crypto

protocol.md               wire format
PRIVACY.md                privacy policy
LICENSE                   MIT licence
docs/play-store.md        what is left to do before a Google Play release
fastlane/                 Google Play listing text
```

## Known limits

- One direction at a time, and one PC with one phone at a time.
- Windows and Android only.
- Bluetooth sound quality depends on the codec your headphones negotiate with the phone.
- If the PC app is killed (not closed) while it has the PC's speakers muted, they stay muted:
  unmute them in Windows.

## Licence

[MIT](LICENSE).
