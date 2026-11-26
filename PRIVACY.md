# AudioBridge privacy policy

Last updated: 26 November 2026

AudioBridge streams sound between a Windows PC and an Android phone that are on the same local
network. This policy covers the Android app (`com.audiobridge`) and its Windows companion app.

## The short version

- The developer receives **nothing** from the app: no audio, no usage data, no identifiers.
- There are no accounts, no ads, no analytics and no third-party tracking code.
- There is no server. Sound goes only between **your phone and your PC**, on your local network,
  and it is encrypted on the way.
- Nothing is recorded: sound is played or sent as it arrives and is never saved to a file.

## What the app does with audio

**PC sound → Phone.** The phone receives the sound your PC plays and plays it through the phone's
current audio output. It is held in memory only for the fraction of a second needed to play it.

**Phone sound → PC.** The phone captures the sound that other apps on the phone are playing
(music, videos, games) and sends it to your PC, which plays it. Android only allows this through
its "record or cast your screen" prompt together with the "Record audio" permission, so the app
asks for both when you start this direction, and only then. With those permissions AudioBridge:

- takes app playback sound only;
- does **not** open or use the microphone;
- does **not** capture, record or send what is on the screen;
- does not get sound from phone calls or from apps that forbid capture (Android withholds it).

Capture stops when you press Stop in the app or in its notification.

In both directions the audio is encrypted between the two devices (X25519 key exchange,
AES-256-GCM) and is sent directly from one of your devices to the other. It does not pass through
any server, and neither the developer nor anyone else receives a copy.

## Network use

The app talks only to devices on your local network (Wi-Fi, or USB tethering). It makes no
connections to the internet.

So that the PC and the phone can find each other and stay on the same direction, a device that
is waiting for the other one announces itself on the local network every few seconds. The
announcement contains a random identifier that the app created for itself (which is how a paired
PC and phone recognise each other), the chosen direction and the app's port number. While the
phone shows a pairing code, its announcement also contains the phone's name (the name you gave it
in Android's settings, or its model name). Other devices on the same network can see these
announcements; they are not sent anywhere else.

## What is stored on your devices

On the phone, in the app's private storage:

- the address and name of the PC it last connected to;
- the pairing information created when you pair the phone with a PC with the 6-digit code
  (the app's own random identifier and, for each paired PC, its identifier, its name and the
  pairing key);
- a few settings, such as whether an explanation has already been shown.

On the PC, the companion app keeps its settings and the same kind of pairing information in
`%AppData%\AudioBridge\settings.json`.

None of this is sent to the developer. No audio is stored on either device.

## Retention and deletion

Because the developer does not receive or hold any data, there is nothing for the developer to
retain or delete. To remove what is stored on your own devices, uninstall the Android app (or
clear its storage in Android's settings), and delete the `%AppData%\AudioBridge` folder on the PC.

## Sharing

No data is shared with or sold to anyone.

## Children

The app is a general-purpose tool. It is not directed at children and it collects no data from
anyone.

## Changes to this policy

If the app changes in a way that affects this policy, this page will be updated and the date at
the top will change.

## Contact

AudioBridge is published at <https://github.com/Stastyle/AudioBridge>.

Questions about privacy: open an issue at <https://github.com/Stastyle/AudioBridge/issues>.
