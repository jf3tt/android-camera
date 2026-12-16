# Android USB Camera

**Website: [jf3tt.github.io/android-camera](https://jf3tt.github.io/android-camera/)** · [Download the latest release](https://github.com/jf3tt/android-camera/releases/latest)

Turns a phone into a Windows webcam: an Android phone over USB (via the scrcpy
server) or an iPhone streaming MJPEG/RTSP over Wi-Fi or USB. The Android stream is decoded by Windows Media Foundation (on the graphics card where
possible). On Windows 11 the Android stream appears as "Android USB Camera (Windows Virtual Camera)". The iPhone stream uses ffmpeg and the existing DirectShow camera.

The app is written in C# (.NET 9) with a native WinUI 3 interface (Windows App SDK):
Mica, the system theme and accent colour, `NavigationView`, settings cards, `InfoBar`
for errors, a tray icon with a native menu. The design follows
[`docs/ui-win11-guidelines.md`](docs/ui-win11-guidelines.md).

![Live preview with Keep me in frame enabled and controls for framing, follow speed and maximum zoom](docs/images/app-main.png)

![720p camera output with background blur at its default strength](docs/images/background-blur.png)

| Narrow window: the controls panel opens over the preview | Settings |
|---|---|
| ![Narrow window](docs/images/app-narrow.png) | ![Settings page](docs/images/app-settings.png) |

![The virtual camera in the Windows Camera app](docs/images/windows-camera.png)

*The screenshots use an [AI-generated caller](docs/images/demo-caller.jpg) in [demo mode](#demo-mode). The blur example shows the same image processed by the app's background blur at 1280 × 720.*

Free and open source under the [MIT License](LICENSE); third-party components are listed in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).


## Install (Windows 11 x64)

Download `AndroidCamera-<version>-win-x64-setup.exe` from the
[latest release](https://github.com/jf3tt/android-camera/releases/latest) (check it against the
`.sha256` file next to it) and run it. Setup asks for administrator rights once (UAC), installs into
`%ProgramFiles%\Android USB Camera` and registers the Windows 11 virtual camera, so no manual step is needed.
The wizard follows the light or dark theme.

- Options: a desktop shortcut and "Start with Windows" (both off by default; the Start menu shortcut is
  always created). The app starts when Setup finishes.
- Updating: the app offers new versions itself (see [Updates](#updates)), or run the newer Setup over the
  installed version. Either way it closes the running app, replaces the files and registers the new camera
  source; your settings stay.
- Removing: *Settings → Apps → Installed apps → Android USB Camera → Uninstall*. It removes the camera
  registration, the files, shortcuts and the autostart entry. A checkbox (off by default) also deletes your
  settings in `%APPDATA%\AndroidCamera`.
- Unattended: `setup.exe /VERYSILENT [/TASKS="desktopicon,autostart"]`;
  `"%ProgramFiles%\Android USB Camera\unins000.exe" /VERYSILENT [/PURGEUSERDATA]`.
- Requirements checked by Setup: Windows 11 (build 22000 or later), x64.

The zip in the same release is the portable alternative: unpack it and register the camera by hand as described
in [Windows 11 camera setup](#windows-11-camera-setup).

## Updates

The app checks the [latest release](https://github.com/jf3tt/android-camera/releases/latest) about 20 seconds after
it starts and then once a day (GitHub's public API, no account or token). When a newer version exists, a banner on
the main window offers **Update now**, **Later** (until the next start) and **Skip this version** (newer versions are
offered again). *Settings → Updates* shows the installed version with its release notes and has **Check now**,
**Check for updates automatically** (on by default) and **Install updates automatically when idle** (off by default).

**Update now** downloads `AndroidCamera-<version>-win-x64-setup.exe` and its `.sha256` file from the release,
then runs Setup with a progress window only. Windows asks for administrator rights (UAC), Setup closes the app,
installs, and starts the new version, which shows "Updated to <version>". If an application (Meet, Teams, the
Camera app…) is using the camera, the banner first warns that its video stops for a few seconds; automatic
installs wait until no application uses the camera. A declined UAC prompt changes nothing (and turns
automatic installs off, so the prompt does not come back every few minutes).

Safety checks:
- Only HTTPS, only `api.github.com` for the release information and only this repository's release download
  URLs (`github.com/jf3tt/android-camera/releases/download/<tag>/…`); redirects are followed only to GitHub's
  asset hosts (`release-assets.githubusercontent.com`, `objects.githubusercontent.com`), each hop checked.
- Drafts and releases marked as pre-releases are ignored; a version number such as `1.2.0-rc.1` is offered only to
  builds that are pre-releases themselves.
- The installer is downloaded into a new folder with a random name under `%TEMP%`, its size must match the
  release, and its SHA-256 must match the `.sha256` file. On any mismatch the file is deleted and nothing runs.
  Before starting it, the app opens the file without write sharing and hashes it again, so it cannot be swapped.
  The folder is deleted when Setup fails and at the next start after an update.
- Requests are not authenticated, so GitHub allows 60 an hour per address: the ETag of the last answer is sent
  back (a "not modified" answer does not count), a rate-limit answer postpones checks until GitHub's reset time,
  and being offline or an error is only logged (a manual **Check now** says what happened).
- Setup is not code-signed yet, so the UAC prompt shows "Unknown publisher" and the `.sha256` file (published next
  to the installer in the same release) is the only integrity check: it protects against corrupted or altered
  downloads and other hosts, not against a compromised GitHub account or release. Signing is prepared:
  `scripts\build-installer.ps1 -SignToolCommand '<signtool sign ...> $f'` signs Setup and the uninstaller; once
  releases are signed, the updater can also require a valid signature with the expected publisher
  (`WinVerifyTrust`) before it runs Setup.

Settings and state (skipped version, time of the last check, ETag) are in `%APPDATA%\AndroidCamera\update.json`.
The in-app update runs Setup with `/SILENT` (`/VERYSILENT` for automatic installs)
`/SUPPRESSMSGBOXES /NORESTART /NOCANCEL /UPDATERESTART[=tray]`. Before replacing files, Setup sets the named event
`Local\AndroidUsbCameraQuitForSetup`, so the app stops the stream and exits cleanly; this installer does not use
Restart Manager, so `/CLOSEAPPLICATIONS` and `/RESTARTAPPLICATIONS` have no effect.

Testing the updater: with `ANDROIDCAMERA_UPDATE_TEST_SERVER=http://127.0.0.1:<port>` the app reads
`/repos/jf3tt/android-camera/releases/latest` and the downloads from a local server instead of GitHub. Only loopback
addresses are accepted (any other value is ignored and logged), downloads and redirects must stay on that server,
and the settings page shows "(update test server)" next to the version. Without the variable nothing changes.

## Build (.NET 9 SDK, Windows x64)

Install the Visual Studio 2022 or 2026 C++ x64 build tools and Windows SDK 10.0.22000 or later to compile the Media Foundation source DLL. The build also embeds three binaries.

| File             | Where it comes from                                     |
|------------------|---------------------------------------------------------|
| `scrcpy.zip`     | the official `scrcpy-win64-v5.0.1.zip`; not committed, downloaded and checksum-verified by `scripts/fetch-scrcpy.ps1` |
| `scrcpy-server`  | committed in `third_party/scrcpy/`: the scrcpy v5.0.1 server with `third_party/scrcpy/camera-controls.patch` (white balance and focus options, and a control message that changes them while the camera streams), replacing the server of `scrcpy.zip`; `bash third_party/scrcpy/build-server.sh` rebuilds it byte for byte (JDK 17+, Android SDK build-tools 36.0.0 and platform 36) |
| `AndroidUSB.dll` | committed in `third_party/softcam/`: [softcam](https://github.com/tshino/softcam) at `fa38d892bd931b761588f9b7641ba49f006953f0` with `third_party/softcam/softcam.patch`, target `softcam`, Release x64 (licence in `third_party/softcam/LICENSE.txt`) |

```
.\scripts\fetch-scrcpy.ps1
dotnet build AndroidCamera.sln -c Release
dotnet test  AndroidCamera.sln -c Release
dotnet publish src/AndroidCamera.App -c Release -r win-x64 -o artifacts/publish
```

`.\scripts\publish.ps1` does the fetch, the publish and the zip `artifacts\AndroidCamera-<version>-win-x64.zip`
(third-party licences in `licenses\`) in one step. `.\scripts\build-installer.ps1` then builds
`artifacts\AndroidCamera-<version>-win-x64-setup.exe` and its `.sha256` from `installer\AndroidCamera.iss`
(Inno Setup 6.7; `-SkipPublish` reuses the published folder, `-Version` overrides `Directory.Build.props`,
`-SignToolCommand` is reserved for code signing). Without Inno Setup it runs `scripts\install-inno-setup.ps1`, which installs
the pinned, checksum-verified Inno Setup for the current user without administrator rights. The result is an
unpackaged, self-contained x64 folder (.NET and the Windows App SDK runtime included): copy it
anywhere. Register the camera source once as described below, then run `AndroidCamera.exe`.

## Continuous integration

`.github/workflows/ci.yml` runs on pull requests (and on demand via `workflow_dispatch`) on the maintainer's self-hosted Windows runner (labels `self-hosted, windows-acam`; it needs the Visual Studio C++ x64 tools and a Windows 11 SDK, the workflow installs the .NET SDK):
fetch scrcpy, restore, build, test and upload `test-results.trx`. Self-contained publishing and the test installer build are skipped on normal pull requests to avoid duplicate heavy builds, and can be requested on demand via `workflow_dispatch` (`package: true`).
Pull requests from forks do not run on that runner: a maintainer builds and tests them (see [CONTRIBUTING.md](CONTRIBUTING.md)).
The workflows have read-only default permissions (only the release job may write), use no secrets and pin every action to a commit.

`.github/workflows/release.yml` is the single authoritative release build and runs when a `v*` tag is pushed (or manually for an existing tag):
build and test on that runner, `scripts/publish.ps1 -Version <tag>`, `scripts/build-installer.ps1` (installing Inno Setup per user with `scripts/install-inno-setup.ps1`, no administrator rights), publish the GitHub Release with
`AndroidCamera-<version>-win-x64.zip`, `AndroidCamera-<version>-win-x64-setup.exe`, their `.sha256` files and the notes
from `docs/release-notes/<tag>.md`, and—for stable latest releases—automatically update the static release metadata (version, date, download URLs and installer size) in `gh-pages`'s `index.html` via `scripts/update-gh-pages.ps1` without touching screenshots or other site assets.

`ffmpeg.exe` is not part of the artifact; see the runtime requirements. The tests that need it
(real H.264 decoding) skip themselves without it, as the Media Foundation ones do on a machine with no decoder.

## Runtime requirements

- Windows 11 x64 (build 22000 or later) for Setup.exe and the Windows 11 virtual camera. The portable zip also
  runs on Windows 10 1809 or newer x64, with the softcam DirectShow camera (Mica and the rounded controls need Windows 11).
- `ffmpeg.exe`, only for an iPhone and as the fallback decoder (Settings → Decoder). The Android
  path works without it. It is looked up in `%ANDROIDCAMERA_FFMPEG%`, next to `AndroidCamera.exe`,
  inside the bundle, then on `PATH`.
- Android: Android 12 or later (scrcpy cannot stream the camera of an older phone; the controls panel says so
  when such a phone is connected) and USB debugging enabled. The bundled adb is used unless `%ADB%` points to another one.
- iPhone over USB: the Apple Mobile Device Service (iTunes or Apple Devices).

### Windows 11 camera setup

Setup.exe does this for you; the steps below are for the portable zip or a local build.
Administrator rights are needed once, for the registration; the app itself never asks for them.

1. Open 64-bit PowerShell as administrator in the built or published app folder (it contains
   `AndroidCamera.exe`, `AndroidCameraSource.dll` and `install-virtual-camera.ps1`).
2. Run `powershell -ExecutionPolicy Bypass -File .\install-virtual-camera.ps1`. It copies the x64 COM
   source to `%ProgramFiles%\Android USB Camera\MediaSource\AndroidCameraSource-<sha256>.dll` and
   registers CLSID `{CE5284AF-13F1-45AC-B1BD-57883B5CED8A}` in HKLM so Windows Camera Frame Server
   (which runs as a service and cannot load DLLs from a user folder) can load it.
3. Close the elevated window and start `AndroidCamera.exe` normally.

Without the registration, starting the Android stream shows an error asking for step 2. To update the
source, rerun the installer from the new build: each build gets its own file name, so a copy that Frame
Server still has loaded is never overwritten. To remove everything, exit the app and close camera
clients, then run `.\install-virtual-camera.ps1 -Uninstall` as administrator. It deletes the HKLM
registration, all installed DLL copies and the empty folders; if Frame Server still holds a DLL it says
so (close camera apps or `Restart-Service FrameServer -Force`, then run it again).

Run the app with ordinary user permissions. Starting Android capture creates a CurrentUser, Session camera. Stopping the stream or exiting releases it. Camera privacy settings must allow desktop apps to access the camera. The source exposes the selected 720p or 1080p size as NV12 at 30 fps. Frame Server can share the stream with compatible clients. [Microsoft API requirements](https://learn.microsoft.com/windows/win32/api/mfvirtualcamera/nf-mfvirtualcamera-mfcreatevirtualcamera)

The COM source adapts the SimpleMediaSource in Microsoft's MIT-licensed sample (revision `626f8b19`). Each running camera has a distinct local pipe intended for its owner and the Windows camera services. [Windows-Camera VirtualCamera sample](https://github.com/microsoft/Windows-Camera/tree/626f8b19c5f367602f2e89c6b314573d3776c9df/Samples/VirtualCamera)

Windows 10 and the iPhone path use the x64 softcam filter registered in HKCU. Clients that enumerate DirectShow filters may also show this legacy device after an upgrade. The Windows 11 Android path surfaces native setup or privacy errors directly.

## Command line

| Argument       | Effect                                                         |
|----------------|----------------------------------------------------------------|
| none           | open the window and start streaming                             |
| `--tray`       | start hidden in the notification area (used by "Start with Windows") |
| `--check`      | show the cameras the Android phone reports                      |
| `--unregister` | remove the per-user softcam registration, its unused DLLs and the autostart entry |

Files live in `%LOCALAPPDATA%\AndroidCamera` (extracted scrcpy, the filter DLL, `androidcamera.log`)
and `%APPDATA%\AndroidCamera\settings.json`. Settings written by the previous (Go) version in
`%APPDATA%\AndroidCameraGo` are imported once; the format is the same. Stream credentials are stored
encrypted with DPAPI for the current user.

The log is structured: every line has a level, the source and the message properties as JSON; it is
rotated at about 1 MB and one previous file is kept.

## Demo mode

Set `ANDROIDCAMERA_DEMO_IMAGE` to an image file (PNG, JPEG, BMP) and start the app: it streams that picture
instead of a phone, through the same preview, picture settings and virtual camera. Settings and the log then live in
`%TEMP%\AndroidCameraDemo`, so your own settings are not touched. The screenshots above were taken this way:

```
$env:ANDROIDCAMERA_DEMO_IMAGE = "docs\images\demo-caller.jpg"; .\AndroidCamera.exe
```

Without the variable the app behaves as usual.

## Features

- Android decoder (Settings → Decoder): **Automatic** (default) uses Media Foundation and switches to
  ffmpeg once, with a notice, if it fails; **Media Foundation** and **ffmpeg** force one of them.
  Media Foundation decodes on the GPU (DXVA through a D3D11 device) and also does the zoom, scaling,
  mirror, brightness, contrast and saturation there; without a usable GPU it decodes in software.
  Late frames are skipped instead of queued.
- Android white balance, focus and exposure, under *Phone camera* on the controls panel. They are set in the phone
  camera and change while it streams (no restart; applications keep getting frames). The lists show
  what the phone camera reports it supports once the stream has started:
  - White balance: **Automatic** (default) follows the light all the time; in mixed light (a blue
    screen or LED and a warm lamp) it keeps shifting the picture between blue and yellow.
    **Automatic, then locked** adapts for a moment and then keeps the colours (AWB lock). The
    presets (daylight, cloudy, shade, twilight, incandescent, fluorescent, warm fluorescent) and
    **Manual temperature** (2000–10000 K) never adapt. Without Android 16's colour-temperature mode
    (the Redmi 9T has none), a temperature is turned into white balance gains and a colour matrix
    from the sensor calibration; on the Redmi 9T 2850 K matches the camera's incandescent preset
    and 6500 K is close to its cloudy preset.
  - Focus: **Continuous autofocus** (default), **Autofocus, then locked** (focuses once, then the
    lens stops hunting) and **Manual** (a fixed distance, shown approximately). A fixed-focus
    camera (the Redmi's front camera) shows no focus choice.
  - Exposure: **Auto** (default) follows changes in light. On supported cameras, **Lock** holds the
    current exposure so the phone stops adjusting when a monitor brightens or dims. When a stream
    starts with **Lock** saved, the phone meters the scene before locking. Choose **Auto** to resume metering.
  These are features of our build of the scrcpy server (`third_party/scrcpy`); the app sends them
  over scrcpy's control socket.
- Live preview with stream statistics (frame rate, bitrate from the phone, uptime).
- "In use" indicator: whether an application currently reads the virtual camera.
  Optionally the phone camera is paused while nobody uses it (10 s grace period).
- Automatic reconnect with backoff (2, 4, 8, then 10 s). The virtual camera stays
  registered meanwhile, so applications keep the device and only see a frozen picture.
- Phone card: model, Android version, battery and temperature (warning from 42 °C).
- Camera list read from the phone (`scrcpy --list-camera-sizes`), with a warning
  when the chosen camera does not offer the selected size or frame rate.
- Controls panel to the right of the preview (the **Controls** button shows or hides it), in six
  collapsible sections that follow the path of the picture:
  - *Source*: the device (Android over USB, iPhone over USB or Wi-Fi), the iPhone stream address,
    and the Android phone camera.
  - *Video quality*: resolution, frame rate and bitrate (Android).
  - *Phone camera* (Android): white balance and focus.
  - *Picture*: digital zoom, mirror, brightness, contrast and saturation. **Image stabilization**
    reduces brief camera shake from desk bumps or tripod movement in the preview and virtual camera.
    It uses a small crop, works alongside auto framing, and can be toggled while streaming.
    It is off by default and the app saves the setting.
  - *Auto framing*: **Keep me in frame** finds the faces in view and smoothly zooms and pans so the
    people stay centred, with **Framing** (wide to close), **Follow speed** and **Maximum zoom**
    (1.2× to 3×, default 2×). It works on top of the digital zoom (the two multiply), keeps the output
    size and shape, never shows anything outside the picture, and returns to the whole picture when
    nobody has been seen for a few seconds. Faces are found offline on the CPU about 8 times a second
    (less when the PC is busy), in every source and application. Off by default; settings are saved.
  - *Background*: turn on **Blur background** and adjust **Blur strength** while streaming. An offline
    person mask keeps the subject sharp in the preview and virtual camera. Blur defaults to off and both settings are saved.
    If blur fails during a call, the stream continues without it and the panel explains why it turned off.

  *Source* and *Video quality* are set once and start collapsed, with their current values in the
  header; the remaining sections are adjusted during a call and start open. Everything applies right away
  and is saved. White balance, focus, exposure and (with the Media Foundation decoder) the picture change
  without restarting the stream (ffmpeg bakes the picture in at start, so there the stream
  restarts once you stop dragging). The camera, frame rate and bitrate restart the stream; the
  restart keeps the virtual camera, so an application that has it open (Google Meet, Teams, the
  Camera app) shows the last picture for a moment and then the new stream, and the panel shows
  "Restarting the stream" meanwhile. A new resolution or another kind of device needs a new
  virtual camera, which such an application would not pick up, so those two are locked while an
  application uses the camera. **Reset picture** restores Phone camera, Picture and Background to their defaults.
  In a window narrower than 880 px the panel opens over the preview instead of beside it.
- Settings (the gear) hold how the stream behaves and the app: decoder, reconnect, pause when
  unused, tray and autostart. They apply immediately (after a short pause while you keep editing).
- Tray icon: show the window, start or stop, mirror, start with Windows, exit.
  Closing the window keeps the camera running in the tray (can be turned off).

## Architecture

```
src/
  AndroidCamera.Core            net9.0, no UI and no Windows APIs: the testable core
  AndroidCamera.Infrastructure  net9.0-windows: adb/scrcpy, ffmpeg, softcam, DPAPI, registry
  AndroidCamera.VirtualCamera   C++ x64 Media Foundation source and session API
  AndroidCamera.ViewModels      net9.0, CommunityToolkit.Mvvm: view models and the camera session
  AndroidCamera.App             WinUI 3: window, pages, tray icon, dependency injection, logging
tests/
  AndroidCamera.Core.Tests, .ViewModels.Tests, .Infrastructure.Tests   xUnit
```

**Core** holds the behaviour: `CameraController` (stream lifecycle: start/stop on a serial worker,
reconnect with backoff, pause when unused, statistics; every operation is cancellable and nothing
blocks a caller), `Preferences` and its validation, `StreamUrl`, the ffmpeg filter chain,
`JsonPreferencesStore` (credentials split off and encrypted), `UsbMuxTunnel` (the iPhone USB tunnel
and a small plist codec), parsers for scrcpy and `dumpsys` output, `PhoneMonitor`, `CameraMonitor`
(sends only what changed) and `MonitorService`.

The core talks to the outside world only through small interfaces, so the pieces behind them can be
replaced:

| Interface | Implementation |
|---|---|
| `IVideoDecoder` (compressed video in, BGR24 frames out, picture settings applied) | `AdaptiveVideoDecoder` → `MediaFoundationDecoder` (Android) or `FFmpegDecoder` (iPhone, fallback) |
| `IFrameSinkFactory` / `IFrameSink` (the virtual camera) | `WindowsCameraSinkFactory`: Media Foundation on Windows 11 for Android, softcam for Windows 10 and iPhone |
| `IFrameSource` | `DeviceSource` → `AndroidSource` (adb + scrcpy server) or `IPhoneSource` (MJPEG/RTSP, optionally through `UsbMuxTunnel`) |
| `IPreferencesPersistence`, `IPreferencesStore`, `ICredentialProtector` | settings file + autostart entry, DPAPI |
| `IAndroidTools` (adb, scrcpy listings) | `AdbClient` |
| `IPersonSegmenter` (background blur), `IFaceDetector` (auto framing) | `SelfieSegmenter`, `FaceDetector` (ONNX Runtime on the CPU) |

**Threading.** The UI thread never waits for a phone: `CameraSession` receives monitor updates on a
background thread and posts them to the UI thread through `IUiDispatcher`; the preview is pulled at
most once per handled picture, so a slow or hidden window lowers the preview rate instead of
building a backlog. Frames are decoded and delivered on the thread pool.

The view models have no UI types (the preview is a reduced BGR frame that the page copies into a
`WriteableBitmap`), so they are tested like the rest.

```
dotnet test AndroidCamera.sln -c Release
```

The software Media Foundation integration test includes an encoded H.264 picture and runs without
ffmpeg. Tests that generate longer clips or exercise the ffmpeg fallback need `ffmpeg.exe`
(set `ANDROIDCAMERA_FFMPEG` or put it on `PATH`).

## Media Foundation decoder

`AndroidCamera.Infrastructure/MediaFoundation` uses [Vortice.MediaFoundation](https://github.com/amerkoleci/Vortice.Windows)
and Vortice.Direct3D11: maintained, typed COM wrappers (about 3 MB added to the published folder)
with no source generator in the build. The scrcpy
stream is parsed by `ScrcpyPacketSource` in Core (codec id, session packets with the picture size,
packets with a timestamp and config/key flags: the wire format of scrcpy 5.0.1), the SPS gives the
real picture size (a size change restarts the decoder), and the MFT is the Microsoft H.264 decoder in
low-latency mode with a D3D11 device manager. A D3D11 video processor converts NV12 to BGRA, zooms,
letterboxes and adjusts the picture on the GPU; only the final frame is read back.

Android hardware encoders often announce level 1.0 and plain Baseline, which makes the DXVA decoder
refuse the stream and silently fall back to software decoding, so the SPS is rewritten in memory
(level 4.2, Constrained Baseline). Without that the decoder uses about twice the CPU and none of the GPU.

## Known limitations

- Windows 11 virtual camera (checked with a Redmi 9T (M2010J19SY, Android 16) on Windows 11 build 26300,
  app started without elevation): the built-in Camera app and a second MediaCapture client receive
  1920x1080 at 30 fps at the same time. Stop, Start, killing the process and disconnecting the phone
  leave nothing behind:
  - **Stop** removes the device within about a second, even while a client is streaming, and the app
    stays responsive; **Start** recreates it with the same device id.
  - When the app **exits or is killed**, Windows removes the session camera with the process, also
    while the Camera app is streaming from it.
  - While the **phone is disconnected** the camera stays and shows the last picture; the stream
    resumes by itself once adb sees the phone again.
  - A client that was streaming when the device disappeared does not reattach on its own. The Camera
    app, for instance, falls back to another camera: choose Android USB Camera again with
    "Change camera".
- The Windows 11 camera exists only while the app streams (a session camera tied to the process); it
  is not visible to other users or sessions and needs Windows 11 (build 22000) or newer. Registering
  the source needs administrator rights once.
- Only 64-bit applications see the camera: there is no 32-bit filter build.
- The tray menu is the native Win32 popup (through H.NotifyIcon): it follows the system theme but
  cannot show the default command in bold.

## Contributing, security and licence

- Bug reports and pull requests: [CONTRIBUTING.md](CONTRIBUTING.md).
- Security problems: report them privately as described in [SECURITY.md](SECURITY.md).
- Licence: [MIT](LICENSE). Third-party components: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
