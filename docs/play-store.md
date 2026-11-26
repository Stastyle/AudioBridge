# Publishing AudioBridge on Google Play

A checklist for the day the Play developer account is approved, in order.

Every Google rule quoted here was checked on the web on **26 November 2026**; the source is given
next to each one and listed again at the end. Rules change: re-open the source if this file is
more than a few months old. Anything marked *(not checked)* comes from general knowledge, not
from a page read that day. Play Console menu paths ("Testing > Internal testing" and so on) are
also from general knowledge; the console is reorganised now and then, so search for the page name
if a path does not match.

State of the project on that date: `applicationId = com.audiobridge`, `minSdk 29`,
`compileSdk 34`, `targetSdk 34`, `versionCode 3`, `versionName "1.1.1"`, AGP 8.5.0, Kotlin 1.9.24,
Gradle 8.9. SDK platforms installed on the build PC: `android-34` and `android-37.0` only.

## What is already in the repo

| Item | Where |
|---|---|
| Release signing from a properties file (unsigned if the file is absent, never the debug key) | `Android/app/build.gradle.kts`, `Android/keystore.properties.example` |
| R8 code and resource shrinking for release | `Android/app/build.gradle.kts`, `Android/app/proguard-rules.pro` |
| Store listing text (title, short and full description, release notes) | `fastlane/metadata/android/en-US/` |
| Privacy policy text | `PRIVACY.md` |

`bundleRelease` and `assembleRelease` were run on 26 November 2026 and succeeded, unsigned
(no keystore exists yet): `app-release.aab` 2,290,171 bytes, `app-release-unsigned.apk`
1,751,546 bytes (the debug APK is about 54 MB). That build included the pairing code that was
added the same day. **This R8-shrunk build has not been run on a phone yet,** and the signed
path of the build script has not been exercised, because no key was created. Do both before the
first upload (steps 4 and 5).

---

## Part 1. Blockers to clear first (no Play account needed)

### 1.1 Raise the target API level to 36 (required)

**Rule.** Since 31 August 2026, "New apps and app updates must target Android 16 (API level 36)
or higher to be submitted to Google Play". An extension to 1 November 2026 could be requested;
that date has passed. (Source: [developer.android.com, target-sdk][target-sdk];
[Play Console Help][target-help].)

**What it means here.** The project targets 34. Play Console will reject the bundle as it is
built today. Nothing was upgraded in this pass; this is what has to change:

1. **Install the Android 16 platform.** In Android Studio: SDK Manager, SDK Platforms, tick
   "Android 16.0 (API level 36)". The build PC has only `android-34` and `android-37.0`.
2. **Upgrade the Android Gradle plugin.** AGP 8.5.0 supports API 34 at most. The minimum AGP for
   API 36 is **8.9.1** ([AGP compatibility table][agp]). In `Android/build.gradle.kts` change
   `com.android.application` from `8.5.0` to `8.9.1` or newer; 8.13.x is the last 8.x line and
   avoids the larger AGP 9 migration.
3. **Upgrade the Gradle wrapper** to what that AGP needs ([same table][agp]): AGP 8.9 and 8.10
   need Gradle 8.11.1; AGP 8.11 to 8.13 need Gradle 8.13. Edit `distributionUrl` in
   `Android/gradle/wrapper/gradle-wrapper.properties` (currently `gradle-8.9-bin.zip`). JDK 17
   or 21 stays fine.
4. **In `Android/app/build.gradle.kts`** set `compileSdk = 36` and `targetSdk = 36`.
5. **Kotlin.** Kotlin 1.9.24 with Compose compiler extension 1.5.14 may keep working under the
   newer AGP; this was not tried. If the Kotlin plugin refuses the AGP version, move to Kotlin
   2.x, where the Compose compiler becomes the Gradle plugin `org.jetbrains.kotlin.plugin.compose`
   and the `composeOptions { kotlinCompilerExtensionVersion }` block is removed *(not checked)*.
6. If the build then asks for a build-tools version that is not installed (the PC has 34.0.0 and
   36.0.0), install it from SDK Manager, SDK Tools.

**Alternative that uses the platform already installed** (`android-37.0`): `compileSdk = 37`
needs AGP **9.1.1** or newer, which needs Gradle 9.3.1 or newer ([same table][agp]). That is a
bigger migration than the one above. If you take it, keep `targetSdk = 36` for now; see the
warning about 37 below.

**Behaviour changes between target 34 and 36 that touch this app** (sources:
[Android 15 changes][b15], [Android 16 changes][b16]). The judgements come from reading the
code, not from a test; test on a phone after the upgrade.

| Change | Applies from | Effect here |
|---|---|---|
| Edge-to-edge is enforced; the opt-out is gone at 36 | 35 / 36 | `MainActivity` already calls `enableEdgeToEdge()` and uses `safeDrawingPadding()`, so it should be fine. Look at the screen once, including the Fold's inner display. `android:statusBarColor` in `themes.xml` stops having an effect; harmless. |
| Audio focus can only be requested by the top app or by an app running a foreground service | 35 | `AudioBridgeService` calls `startForeground` before `requestAudioFocus`. Should be fine. |
| Predictive back is on by default; `onBackPressed` is no longer called | 36 | The app does not intercept Back. Nothing to do. |
| Orientation and resizability limits are ignored on screens of 600dp and wider | 36 | The manifest sets none. Nothing to do. |
| `BOOT_COMPLETED` receivers may not start `mediaPlayback` / `mediaProjection` services | 35 | The app has no boot receiver. Nothing to do. |
| Local network permission | opt-in only at 36 | Nothing to do at 36. See below for 37. |

**Do not set `targetSdk = 37` yet.** For apps that target Android 17 (API 37), local network
access is blocked until the user grants the new runtime permission `ACCESS_LOCAL_NETWORK`; apps
targeting 36 or lower keep local network access through `INTERNET`
([local network permission][lnp], [Android 17 changes][b17]). AudioBridge is nothing but local
network traffic (TCP 12345, UDP broadcast 12344), so a build targeting 37 without that permission
request would stop working on Android 17 phones. That is source work for a later release. Play
has raised the required target level every August in recent years, so expect 37 to become
mandatory eventually; no date for it was found.

### 1.2 Decide the application ID (it is permanent)

- **Checked 26 November 2026:** `https://play.google.com/store/apps/details?id=com.audiobridge`
  returns HTTP 404, also with `gl=US`, `gl=IL` and `gl=DE`. The same request for an existing app
  returns 200. So there is **no public listing** with this ID today.
- That does not prove the ID is free. An ID held by a draft, unpublished, removed or
  region-limited app is taken as well, and "Package names can't be deleted or re-used"
  ([Create and set up your app][create-app]). You only find out for certain at **Create app** in
  Play Console.
- "Package names for app files are unique and permanent, so name them carefully"
  ([same page][create-app]). After the first upload the ID can never be changed; a different ID
  is a different app with its own listing, installs and reviews.
- `com.audiobridge` is the reverse of the domain `audiobridge.com`. If you do not own that
  domain, the name is short, generic and likely to collide. The convention is the reverse of a
  domain you control *(not checked)*. Safer shapes:
  - `io.github.<your-github-username>.audiobridge` if the project lives on GitHub;
  - `<your-domain-reversed>.audiobridge`, for example `dev.yourname.audiobridge`.
- To change it, edit only `applicationId` in `Android/app/build.gradle.kts`. `namespace` (and so
  the Kotlin package and file layout) can stay `com.audiobridge`. Also update the ID mentioned in
  `PRIVACY.md`. Nothing was changed in this pass.

### 1.3 Source changes Play policy asks for

Both were done on 26 November 2026:

1. **Privacy policy inside the app.** The User Data policy requires "a privacy policy link in the
   designated field within Play Console" and also "a privacy policy link or text within the app
   itself" ([User Data policy][user-data]). The main screen now has a **Privacy policy** link
   (shown while nothing is playing) that opens
   `https://github.com/Stastyle/AudioBridge/blob/main/PRIVACY.md`. If the policy moves, change
   `PRIVACY_URL` in `MainActivity.kt`.
2. **Pairing and direction following.** The store listing and `PRIVACY.md` were re-read against
   the finished features and corrected.

Still open:

- [ ] **"Check for updates" and `REQUEST_INSTALL_PACKAGES`.** Added after the list above. The
      app downloads `AudioBridge.apk` from GitHub Releases and hands it to Android's installer,
      which needs `REQUEST_INSTALL_PACKAGES` in the manifest. Play's Device and Network Abuse
      policy forbids an app from updating itself outside Play, and that permission is restricted.
      A copy installed from Play never self-updates (`Updater.installedFromPlay` opens the Play
      listing instead), but the permission is still in the bundle. Before uploading, either remove
      the permission and the FileProvider from the Play build (for example with a `play` product
      flavor), or be ready to justify it in the Play Console declaration.

### 1.4 Things only you can supply

- [ ] The **privacy policy URL** for the Play Console field: the GitHub page above works as long
      as the repository stays public. The policy must contain "Developer information and a
      privacy point of contact" ([User Data policy][user-data]): its Contact section currently
      points at the GitHub repository and its issue tracker. Replace that with the developer
      name shown on Google Play and an email address if Play's review asks for them.
- [x] A public download link for the Windows app: `full_description.txt` points at
      `https://github.com/Stastyle/AudioBridge/releases/latest`. Without the PC app the Android
      app does nothing, and reviewers need it too.
- [ ] A contact **email address** for the store listing (Play asks for one when the app is
      created; [Create and set up your app][create-app]).
- [ ] Graphics and video, see 1.6.
- [ ] If the account is a personal one: **12 people** willing to install a test build and stay
      opted in for 14 days, see step 8.

### 1.5 Create the upload key

How signing works on Play ([Play App Signing][signing-help], [Sign your app][signing-dev]):

- Play uses **two keys**. The **app signing key** signs what users install; for a new app Google
  generates it and keeps it, and you never hold it. The **upload key** is yours: you sign each
  `.aab` with it so Play knows the upload comes from you. "The key you use to sign your first
  release becomes your upload key."
- If the upload key is lost or stolen you are not locked out of the app: create a new key and
  use **Request upload key reset** on the Play app signing page. An app signing key that you
  manage yourself has no such rescue, which is the reason to let Google generate it.
- Requirements: the upload key must be RSA, 2048 bits or more; a key used for Play must be valid
  beyond 22 October 2033, and 25 years or more is recommended.
- Because Play re-signs the app with Google's key, a copy installed from Play cannot update a
  copy installed from `releases/AudioBridge.apk` (debug key) or from your own signed APK. The
  old copy has to be uninstalled first.

Run this yourself, in PowerShell. It was not run in this pass and no key or password was created.
Keep the keystore **outside the repository**:

```powershell
& "C:\Program Files\Java\jdk-21\bin\keytool.exe" -genkeypair -v `
  -storetype PKCS12 `
  -keystore "$env:USERPROFILE\keys\audiobridge-upload.jks" `
  -alias upload `
  -keyalg RSA -keysize 4096 `
  -validity 10000
```

(Create the `keys` folder first. `keytool` asks for a password and for your name and country; with
a PKCS12 keystore the key password is the same as the keystore password. 10000 days is about 27
years. Do not put the password on the command line.)

Then:

1. Copy `Android/keystore.properties.example` to `Android/keystore.properties` and fill in the
   path (forward slashes), the password twice, and `keyAlias=upload`.
2. Store a copy of the `.jks` file and the password somewhere that is not this PC.
3. Make sure neither file can be committed: the lines for `.gitignore` are at the end of this
   document.

To get the certificate Play asks for in an upload key reset:

```powershell
& "C:\Program Files\Java\jdk-21\bin\keytool.exe" -export -rfc `
  -keystore "$env:USERPROFILE\keys\audiobridge-upload.jks" -alias upload `
  -file upload_certificate.pem
```

### 1.6 Graphics and video still missing

None of these exist in the repo. Sizes are from [Add preview assets][assets].

| Asset | Requirement | Status |
|---|---|---|
| App icon for the listing | 512 x 512 px, 32-bit PNG with alpha, at most 1024 KB | missing (the app only has a vector adaptive icon) |
| Feature graphic | 1024 x 500 px, JPEG or 24-bit PNG without alpha | missing |
| Phone screenshots | at least 2, up to 8; JPEG or 24-bit PNG; each side 320 to 3840 px; 9:16 portrait or 16:9 landscape | missing |
| Tablet / foldable screenshots | optional | missing |
| Foreground service demo video(s) | one link per declared service type (one video may cover both), see step 7 | missing |
| Preview video for the listing | not required for apps | not needed |

Useful screenshots: the idle screen with both buttons; "PC sound → Phone" while playing; "Phone
sound → PC" while sending; the pairing code.

If you upload with fastlane later, its folder convention is
`fastlane/metadata/android/en-US/images/icon.png`, `featureGraphic.png` and
`phoneScreenshots/1.png ...` *(not checked)*. Uploading by hand in Play Console works as well.

---

## Part 2. The day the account is approved

### Step 1. Finish account verification

- Identity verification of the account ([required information][account-info]).
- A new **personal** account must also "verify that they have access to a real Android mobile
  device using the Play Console mobile app" before it can make an app available: a physical,
  non-rooted device on Android 10 or newer, signed in as the account owner
  ([Device verification][device-verif]).
- An organisation account needs a D-U-N-S number instead and is not subject to the closed-testing
  rule in step 8 ([required information][account-info], [testing requirements][testing]).

### Step 2. Create the app

Play Console, **Create app** ([Create and set up your app][create-app]):

- App name: `AudioBridge: PC & phone sound` (from `title.txt`, 29 of 30 characters).
- Default language: English (United States). App, not game. Free.
- Accept the Developer Program Policies, US export laws and Play App Signing terms.
- The package name is fixed by the first bundle you upload. Have the decision from 1.2 made.

### Step 3. Set the version

In `Android/app/build.gradle.kts`:

- `versionCode` must be higher than any code already uploaded for this app; Play refuses a reused
  one, and the largest allowed value is 2100000000 ([Version your app][versioning]). Code 2 has
  never been uploaded, so the first upload may be 2. Every later upload needs +1, including a
  re-upload after a rejected or broken build.
- `versionName` is what users see ("1.1").
- Release notes live in `fastlane/metadata/android/en-US/changelogs/<versionCode>.txt` (Play's
  limit is 500 characters *(not checked)*; the current file has about 240). `2.txt` exists. If you bump the code, add a file with the new number.

### Step 4. Build the signed bundle

`Android/keystore.properties` must exist (1.5). From Git Bash, in `Android/`:

```bash
JAVA_HOME="C:/Program Files/Java/jdk-21" \
JAVA_TOOL_OPTIONS="-Djdk.net.unixdomain.tmpdir=Q:/no-such-dir" \
./gradlew.bat bundleRelease assembleRelease --console=plain
```

Or from PowerShell, in `Android\`:

```powershell
$env:JAVA_HOME = 'C:\Program Files\Java\jdk-21'
$env:JAVA_TOOL_OPTIONS = '-Djdk.net.unixdomain.tmpdir=Q:/no-such-dir'
.\gradlew.bat bundleRelease assembleRelease --console=plain
```

(`JAVA_TOOL_OPTIONS` works around "Unable to establish loopback connection" on this PC; see the
README.)

Outputs:

| File | What it is |
|---|---|
| `Android/app/build/outputs/bundle/release/app-release.aab` | **the file to upload to Play** |
| `Android/app/build/outputs/apk/release/app-release.apk` | the same code as an installable APK, for your own test (named `app-release-unsigned.apk` when there is no keystore) |
| `Android/app/build/outputs/mapping/release/mapping.txt` | R8 mapping for reading crash reports; it is already inside the `.aab` |

The `.aab` has the same name whether it is signed or not. Check before uploading:

```powershell
& "C:\Program Files\Java\jdk-21\bin\jarsigner.exe" -verify app\build\outputs\bundle\release\app-release.aab
```

It must print `jar verified.` An unsigned bundle prints `jar is unsigned.` (that is what today's
build prints) and Play would not accept it.

### Step 5. Test the release build on a phone

The release build is shrunk by R8 and has only been compiled, never run. Install
`app-release.apk` on a phone (uninstall any older AudioBridge first: different signing key) and
run both directions against the PC app once. If something that works in the debug build fails
here, the fix is a keep rule in `Android/app/proguard-rules.pro`.

### Step 6. Upload to internal testing

Play Console, **Testing > Internal testing > Create new release**:

1. Play App Signing: leave the default (Google generates the app signing key). The key that
   signed this bundle becomes the upload key ([Sign your app][signing-dev]).
2. Upload `app-release.aab`.
3. Release notes: paste `changelogs/<versionCode>.txt`.
4. Save, review, roll out to internal testing. Add your own Google account as a tester and install
   from the opt-in link.

Internal testing has no tester-count requirement and is "optional, but recommended as a starting
point" ([testing requirements][testing]). After the upload Play Console inspects the bundle and
opens the declaration tasks of step 7.

### Step 7. Store listing and App content declarations

**Store listing** (Grow users > Store presence > Main store listing): paste `title.txt`,
`short_description.txt` (77 of 80 characters) and `full_description.txt` (under 3,000 of 4,000).
Upload the icon, feature graphic and screenshots from 1.6.
Category: Tools. Add the contact email.

**App content page.** Fill in every task Play Console lists there. For this app:

| Declaration | Answer |
|---|---|
| Privacy policy | the public URL of `PRIVACY.md`. Required even for apps that collect nothing ([Data safety][data-safety]). |
| Ads | No, the app contains no ads. |
| App access | All functionality is available without sign-in or special access. There are no accounts. |
| Content rating | Fill in the questionnaire: utility / tool category, "No" to every content question (no violence, sexual content, gambling, user-to-user communication, location sharing, purchases). The questionnaire issues the rating; unrated apps may be removed ([Prepare your app for review][app-content]). |
| Target audience | Adults / 13 and over. Do not tick age groups under 13; the app is not made for children, and ticking them brings the Families policy into play. |
| Advertising ID | No. The merged release manifest has no `AD_ID` permission. |
| Data safety | see below |
| Foreground service permissions | see below |

Reviewers cannot try the app without the Windows companion. There is no dedicated field for that
as far as was found, so make sure the download link is in the full description and visible in the
demo video.

**Data safety form** ([Data safety][data-safety]). Every app must complete it, including apps on
closed and open testing tracks.

- *Does your app collect or share any of the required user data types?* **No.**
- Why that is the accurate answer: Play defines "collect" as "transmitting data from your app off
  a user's device", and excludes data that is processed only on the device and data that is
  end-to-end encrypted so that it is not "readable by any intermediary entity, including the
  developer". The only thing that leaves the phone is audio that the user chose to send, encrypted
  from the phone to the user's own PC on the local network. No developer server exists, and there
  are no analytics, ads, crash reporting or accounts. The discovery broadcast (port, device
  name, random app identifier) stays on the local network.
- "Sharing" means transferring data to a third party. There is none.
- If the form still asks: data is encrypted in transit (AES-256-GCM); there is no data for which a
  user could request deletion, because the developer holds none.
- This is a reading of Google's definitions, not a ruling from Google, and the declaration is made
  in your name. If the app ever gains a server, analytics or crash reporting, the form must change.

**Foreground service declaration** ([Understanding foreground service requirements][fgs]). Apps
that target Android 14 or higher must declare every foreground service type they use, on the App
content page. For each type you give: a description of the app functionality that uses it, the
user impact if the task is deferred or interrupted, a **video link**, and a use case chosen from
a list. "The video should demonstrate the steps the user needs to take in your app in order to
trigger the feature."

The manifest declares `mediaPlayback|mediaProjection`, so there are two entries.

1. **Media playback** (`FOREGROUND_SERVICE_MEDIA_PLAYBACK`)
   - Use case to pick: *Media Playback* (continuing audio playback in the background, including
     streaming).
   - Description (draft): "When the user taps 'PC sound → Phone', the app receives the audio their
     Windows PC is playing over the local network and plays it on the phone. The foreground
     service keeps playback running when the screen is off or another app is in front. The user
     stops it with Stop in the app or in the notification."
   - Impact if deferred or interrupted (draft): "Playback is live audio. If the service is
     deferred, the user hears nothing after tapping the button; if it is interrupted, the sound
     they are listening to cuts out."
   - Video: it must show a user starting playback. Show the phone: open the app, tap
     "PC sound → Phone", the notification appears, sound plays, switch to another app or turn the
     screen off and it keeps playing, then Stop.
2. **Media projection** (`FOREGROUND_SERVICE_MEDIA_PROJECTION`)
   - Use case to pick: *Media or Content Projection and streaming or recording with
     MediaProjection API*.
   - Description (draft): "When the user taps 'Phone sound → PC', the app uses MediaProjection
     with AudioPlaybackCapture to capture the audio other apps are playing and streams it,
     encrypted, to the user's own PC on the local network. Android requires a mediaProjection
     foreground service for this. Only audio is captured: no screen content and no microphone."
   - Impact if deferred or interrupted (draft): "The stream is live. If the service is deferred,
     the capture consent the user just gave cannot be used and nothing is sent; if it is
     interrupted, the sound on the PC stops."
   - Video: it must show the user starting the capture or stream. Show:
     tap "Phone sound → PC", the app's explanation dialog, Android's "record or cast" prompt,
     Allow, the notification, music playing on the phone and being heard from the PC, then Stop.

Host the video where a reviewer can open the link without signing in (an unlisted YouTube video
is the usual choice *(not checked)*). One video that shows both flows can be linked in both
entries.

### Step 8. Closed test (personal accounts)

Still in force when checked: "Developers with personal accounts created after November 13, 2023,
must run a closed test for their app with a minimum of 12 testers who have been opted in
continuously for at least 14 days" before they can apply for production
([testing requirements][testing]).

1. Testing > Closed testing: create a track, add at least 12 testers by email list or Google
   Group, and release the same bundle to it (promote it from internal testing).
2. Send the testers the opt-in link. A tester who opts out and back in starts the 14 days again,
   so recruit a few more than 12.
3. After 14 days with 12 testers continuously opted in, **Apply for production** appears on the
   Dashboard. The form asks about the closed test (how testers were recruited, what feedback came
   back), about the app (audience, what it is for) and about production readiness (what you
   changed after testing). Google says the review usually takes about a week.

An organisation account skips this step.

### Step 9. Production

Once production access is granted: Production > Create new release, promote the tested bundle or
upload a newer one (with a higher `versionCode`), choose countries, send for review.

## For every later update

1. `versionCode` + 1 and the new `versionName` in `Android/app/build.gradle.kts`.
2. New `fastlane/metadata/android/en-US/changelogs/<versionCode>.txt`.
3. Build and verify as in step 4, test as in step 5.
4. Upload `app-release.aab` to the track, paste the release notes, roll out.
5. If permissions, service types, network behaviour or data handling changed: update the
   declarations of step 7 and `PRIVACY.md` in the same release.

## Lines for `.gitignore`

`.gitignore` was not edited in this pass. Add:

```gitignore
# Release signing: never commit keys or passwords
Android/keystore.properties
*.jks
*.keystore
*.p12
*.pfx
upload_certificate.pem
```

## Sources (all read 26 November 2026)

- [Meet Google Play's target API level requirement][target-sdk] (developer.android.com)
- [Target API level requirements for Google Play apps][target-help] (Play Console Help)
- [Android Gradle plugin: versions and minimum tool versions per API level][agp]
- [Behavior changes: apps targeting Android 15][b15], [Android 16][b16], [Android 17][b17]
  (the Android 17 page and the [local network permission][lnp] page were read as search-result
  summaries, not in full)
- [Create and set up your app][create-app] (package names are permanent)
- Play Store listing check for `com.audiobridge`: HTTP 404 for US, IL and DE
- [Understanding foreground service and full-screen intent requirements][fgs]
- [Provide information for Google Play's Data safety section][data-safety]
- [User Data policy][user-data] (privacy policy in the Console and in the app)
- [Prepare your app for review][app-content] (App content declarations)
- [App testing requirements for new personal developer accounts][testing]
- [Device verification requirements for new developer accounts][device-verif] and
  [Required information to create a developer account][account-info] (the second as a
  search-result summary)
- [Use Play App Signing][signing-help] and [Sign your app][signing-dev]
- [Add preview assets to showcase your app][assets]
- [Version your app][versioning]

[target-sdk]: https://developer.android.com/google/play/requirements/target-sdk
[target-help]: https://support.google.com/googleplay/android-developer/answer/11926878
[agp]: https://developer.android.com/build/releases/about-agp
[b15]: https://developer.android.com/about/versions/15/behavior-changes-15
[b16]: https://developer.android.com/about/versions/16/behavior-changes-16
[b17]: https://developer.android.com/about/versions/17/behavior-changes-17
[lnp]: https://developer.android.com/privacy-and-security/local-network-permission
[create-app]: https://support.google.com/googleplay/android-developer/answer/9859152
[fgs]: https://support.google.com/googleplay/android-developer/answer/13392821
[data-safety]: https://support.google.com/googleplay/android-developer/answer/10787469
[user-data]: https://support.google.com/googleplay/android-developer/answer/10144311
[app-content]: https://support.google.com/googleplay/android-developer/answer/9859455
[testing]: https://support.google.com/googleplay/android-developer/answer/14151465
[device-verif]: https://support.google.com/googleplay/android-developer/answer/14316361
[account-info]: https://support.google.com/googleplay/android-developer/answer/13628312
[signing-help]: https://support.google.com/googleplay/android-developer/answer/9842756
[signing-dev]: https://developer.android.com/studio/publish/app-signing
[assets]: https://support.google.com/googleplay/android-developer/answer/9866151
[versioning]: https://developer.android.com/studio/publish/versioning
