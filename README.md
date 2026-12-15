# Android USB Camera

Turns a phone into a Windows webcam: an Android phone over USB (via the scrcpy
server) or an iPhone streaming MJPEG/RTSP over Wi-Fi or USB. The Android stream is decoded by Windows Media Foundation (on the graphics card where
possible). On Windows 11 the Android stream appears as "Android USB Camera (Windows Virtual Camera)". The iPhone stream uses ffmpeg and the existing DirectShow camera.

The app is written in C# (.NET 9) with a native WinUI 3 interface (Windows App SDK):
Mica, the system theme and accent colour, `NavigationView`, settings cards, `InfoBar`
for errors, a tray icon with a native menu. The design follows
[`docs/ui-win11-guidelines.md`](docs/ui-win11-guidelines.md).


## Install (Windows 11 x64)

Download `AndroidCamera-<version>-win-x64-setup.exe` from the
[latest release](https://github.com/jf3tt/android-camera/releases/latest) (check it against the
`.sha256` file next to it) and run it. Setup asks for administrator rights once (UAC), installs into
`%ProgramFiles%\Android USB Camera` and registers the Windows 11 virtual camera, so no manual step is needed.
The wizard follows the light or dark theme.

![Setup wizard](docs/images/installer-wizard.png)

- Options: a desktop shortcut and "Start with Windows" (both off by default; the Start menu shortcut is
  always created). The app starts when Setup finishes.
- Updating: run the newer Setup over the installed version. It closes the running app, replaces the files and
  registers the new camera source; your settings stay.
- Removing: *Settings → Apps → Installed apps → Android USB Camera → Uninstall*. It removes the camera
  registration, the files, shortcuts and the autostart entry. A checkbox (off by default) also deletes your
  settings in `%APPDATA%\AndroidCamera`.
- Unattended: `setup.exe /VERYSILENT [/TASKS="desktopicon,autostart"]`;
  `"%ProgramFiles%\Android USB Camera\unins000.exe" /VERYSILENT [/PURGEUSERDATA]`.
- Requirements checked by Setup: Windows 11 (build 22000 or later), x64.

The zip in the same release is the portable alternative: unpack it and register the camera by hand as described
in [Windows 11 camera setup](#windows-11-camera-setup).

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

`.github/workflows/ci.yml` runs on pushes to main and on pull requests on the self-hosted Windows runner (labels `self-hosted, windows-acam`; it needs the Visual Studio C++ x64 tools and a Windows 11 SDK, the workflow installs the .NET SDK):
fetch scrcpy, restore, build, test and `dotnet publish`; the published folder is uploaded as the
artifact `AndroidCamera-win-x64-<commit>` (kept 30 days) together with a SHA-256 file. It also builds a test installer
`AndroidCamera-<version>-ci.<commit>-win-x64-setup.exe` (artifact `AndroidCamera-win-x64-<commit>-setup`).

`.github/workflows/release.yml` runs when a `v*` tag is pushed (or manually for an existing tag): the same
build and tests on that runner, then `scripts/publish.ps1 -Version <tag>` and a GitHub Release with
`AndroidCamera-<version>-win-x64.zip`, `AndroidCamera-<version>-win-x64-setup.exe`, their `.sha256` files and the notes
from `docs/release-notes/<tag>.md`. Both workflows install Inno Setup on the runner with `scripts/install-inno-setup.ps1`
(per user, no administrator rights).

`ffmpeg.exe` is not part of the artifact; see the runtime requirements. The tests that need it
(real H.264 decoding) skip themselves without it, as the Media Foundation ones do on a machine with no decoder.

## Runtime requirements

- Windows 11 x64 (build 22000 or later) for Setup.exe and the Windows 11 virtual camera. The portable zip also
  runs on Windows 10 1809 or newer x64, with the softcam DirectShow camera (Mica and the rounded controls need Windows 11).
- `ffmpeg.exe`, only for an iPhone and as the fallback decoder (Settings → Decoder). The Android
  path works without it. It is looked up in `%ANDROIDCAMERA_FFMPEG%`, next to `AndroidCamera.exe`,
  inside the bundle, then on `PATH`.
- Android: USB debugging enabled. The bundled adb is used unless `%ADB%` points to another one.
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

## Features

- Android decoder (Settings → Decoder): **Automatic** (default) uses Media Foundation and switches to
  ffmpeg once, with a notice, if it fails; **Media Foundation** and **ffmpeg** force one of them.
  Media Foundation decodes on the GPU (DXVA through a D3D11 device) and also does the zoom, scaling,
  mirror, brightness, contrast and saturation there; without a usable GPU it decodes in software.
  Late frames are skipped instead of queued.
- Android white balance and focus, under *Camera* on the picture panel. They are set in the phone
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
- Picture panel to the right of the preview (the **Picture** button shows or hides it): digital
  zoom and mirror under *Framing*, brightness, contrast and saturation under *Color*, white balance
  and focus under *Camera* (Android), and **Reset** for the panel only. Changes apply to the picture right away and are saved; with the Media
  Foundation decoder they do not restart the stream (ffmpeg bakes them in at start, so there the
  stream restarts once you stop dragging). In a window narrower than 880 px the panel opens over
  the preview instead of beside it.
- Settings (the gear) hold the stream and the app: device, camera, resolution, frame rate,
  bitrate, decoder, reconnect, pause when unused, tray and autostart. They apply immediately
  (after a short pause while you keep editing); only changes that affect the stream restart it. A
  restart keeps the virtual camera (unless the resolution changes), so an application that has it
  open (Google Meet, Teams, the Camera app) shows the last picture for a moment and then the new
  stream, without reopening the camera.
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
