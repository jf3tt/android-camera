# Android USB Camera

Turns a phone into a Windows webcam: an Android phone over USB (via the scrcpy
server) or an iPhone streaming MJPEG/RTSP over Wi-Fi or USB. The Android stream is decoded by Windows Media Foundation (on the graphics card where
possible). On Windows 11 the Android stream appears as "Android USB Camera (Windows Virtual Camera)". The iPhone stream uses ffmpeg and the existing DirectShow camera.

The app is written in C# (.NET 9) with a native WinUI 3 interface (Windows App SDK):
Mica, the system theme and accent colour, `NavigationView`, settings cards, `InfoBar`
for errors, a tray icon with a native menu. The design follows
[`docs/ui-win11-guidelines.md`](docs/ui-win11-guidelines.md).


## Build (.NET 9 SDK, Windows x64)

Install the Visual Studio 2022 or 2026 C++ x64 build tools and Windows SDK 10.0.22000 or later to compile the Media Foundation source DLL. The build also embeds two binaries.

| File             | Where it comes from                                     |
|------------------|---------------------------------------------------------|
| `scrcpy.zip`     | the official `scrcpy-win64-v5.0.1.zip`; not committed, downloaded and checksum-verified by `scripts/fetch-scrcpy.ps1` (or `scripts/fetch-scrcpy.sh`) |
| `AndroidUSB.dll` | committed in `third_party/softcam/`: [softcam](https://github.com/tshino/softcam) at `fa38d892bd931b761588f9b7641ba49f006953f0` with `third_party/softcam/softcam.patch`, target `softcam`, Release x64 (licence in `third_party/softcam/LICENSE.txt`) |

```
.\scripts\fetch-scrcpy.ps1
dotnet build AndroidCamera.sln -c Release
dotnet test  AndroidCamera.sln -c Release
dotnet publish src/AndroidCamera.App -c Release -r win-x64 -o artifacts/publish
```

`.\scripts\publish.ps1` does the fetch, the publish and a zip in one step. The result is an
unpackaged, self-contained x64 folder (.NET and the Windows App SDK runtime included): copy it
anywhere. Register the camera source once as described below, then run `AndroidCamera.exe`.

## Continuous integration

`.github/workflows/ci.yml` runs on every push and pull request on `windows-latest`:
fetch scrcpy, restore, build, test and `dotnet publish`; the published folder is uploaded as the
artifact `AndroidCamera-win-x64-<commit>` (kept 30 days) together with a SHA-256 file.

`ffmpeg.exe` is not part of the artifact; see the runtime requirements. The tests that need it
(real H.264 decoding) skip themselves without it, as the Media Foundation ones do on a machine with no decoder.

## Runtime requirements

- Windows 10 1809 or newer (Windows 11 recommended: Mica and the rounded controls need it).
- `ffmpeg.exe`, only for an iPhone and as the fallback decoder (Settings → Decoder). The Android
  path works without it. It is looked up in `%ANDROIDCAMERA_FFMPEG%`, next to `AndroidCamera.exe`,
  inside the bundle, then on `PATH`.
- Android: USB debugging enabled. The bundled adb is used unless `%ADB%` points to another one.
- iPhone over USB: the Apple Mobile Device Service (iTunes or Apple Devices).

### Windows 11 camera setup

From the built app folder, run `.\install-virtual-camera.ps1` once in elevated 64-bit PowerShell. It copies the x64 COM source into Program Files and registers its CLSID in HKLM so Windows Camera Frame Server can load it. To update the source, stop streaming and rerun the installer from the new build. To remove the registration and DLLs, close camera clients and use `.\install-virtual-camera.ps1 -Uninstall`.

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
- Live preview with stream statistics (frame rate, bitrate from the phone, uptime).
- "In use" indicator: whether an application currently reads the virtual camera.
  Optionally the phone camera is paused while nobody uses it (10 s grace period).
- Automatic reconnect with backoff (2, 4, 8, then 10 s). The virtual camera stays
  registered meanwhile, so applications keep the device and only see a frozen picture.
- Phone card: model, Android version, battery and temperature (warning from 42 °C).
- Camera list read from the phone (`scrcpy --list-camera-sizes`), with a warning
  when the chosen camera does not offer the selected size or frame rate.
- Settings apply immediately (after a short pause while you keep editing); only changes that
  affect the stream restart it.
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

| Interface | Today | Planned |
|---|---|---|
| `IVideoDecoder` (compressed video in, BGR24 frames out, picture settings applied) | `AdaptiveVideoDecoder` → `MediaFoundationDecoder` (Android) or `FFmpegDecoder` (iPhone, fallback) | |
| `IFrameSinkFactory` / `IFrameSink` (the virtual camera) | `WindowsCameraSinkFactory`: Media Foundation on Windows 11 for Android, softcam for Windows 10 and iPhone | |
| `IFrameSource` | `DeviceSource` → `AndroidSource` (adb + scrcpy server) or `IPhoneSource` (MJPEG/RTSP, optionally through `UsbMuxTunnel`) | |
| `IPreferencesPersistence`, `IPreferencesStore`, `ICredentialProtector` | settings file + autostart entry, DPAPI | |
| `IAndroidTools` (adb, scrcpy listings) | `AdbClient` | |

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

- Only 64-bit applications see the camera: there is no 32-bit filter build.
- The tray menu is the native Win32 popup (through H.NotifyIcon): it follows the system theme but
  cannot show the default command in bold.
