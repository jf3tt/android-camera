# Android USB Camera

Turns a phone into a Windows webcam: an Android phone over USB (via the scrcpy
server) or an iPhone streaming MJPEG/RTSP over Wi-Fi or USB. Frames are decoded
by ffmpeg and passed to a DirectShow virtual camera, "Android USB Camera".

## Build (Go 1.22+)

The executable embeds two binaries:

| File             | Where it comes from                                     |
|------------------|---------------------------------------------------------|
| `scrcpy.zip`     | the official `scrcpy-win64-v5.0.1.zip`; not committed, downloaded and checksum-verified by `scripts/fetch-scrcpy.sh` (or `scripts\fetch-scrcpy.ps1` on Windows) |
| `AndroidUSB.dll` | committed: [softcam](https://github.com/tshino/softcam) at `fa38d892bd931b761588f9b7641ba49f006953f0` with `third_party/softcam/softcam.patch`, target `softcam`, Release x64 (licence in `third_party/softcam/LICENSE.txt`) |

`camera_windows_amd64.syso` holds the window icon (resource 1, drawn from
`assets/icons/`). Build on Windows or cross-compile from Linux/WSL:

```
scripts/fetch-scrcpy.sh
GOOS=windows GOARCH=amd64 go build -trimpath -ldflags "-s -w -H windowsgui" -o AndroidCamera.exe .
```

On Windows (PowerShell):

```
.\scripts\fetch-scrcpy.ps1
$env:GOOS="windows"; $env:GOARCH="amd64"
go build -trimpath -ldflags "-s -w -H windowsgui" -o AndroidCamera.exe .
```

## Continuous integration

`.github/workflows/ci.yml` runs on every push and pull request:

1. **test** (Ubuntu): `gofmt`, `go mod tidy` check, `go vet` for Linux and
   Windows, `go test -race`.
2. **build** (after test passes): cross-compiles `AndroidCamera.exe` and uploads
   it with `README.md` and a SHA-256 file as the artifact
   `AndroidCamera-<commit>` (kept 30 days, Actions → the run → Artifacts).

`ffmpeg.exe` is not part of the artifact; see the runtime requirements.

## Runtime requirements

- Microsoft Edge WebView2 Runtime (included with Windows 11).
- `ffmpeg.exe`. It is looked up in `%ANDROIDCAMERA_FFMPEG%`, next to
  `AndroidCamera.exe`, inside the bundle, then on `PATH`.
- Android: USB debugging enabled. The bundled adb is used unless `%ADB%` points
  to another one.
- iPhone over USB: the Apple Mobile Device Service (iTunes or Apple Devices).

## Command line

| Argument       | Effect                                                         |
|----------------|----------------------------------------------------------------|
| none           | open the settings window and start streaming                    |
| `--tray`       | start hidden in the notification area (used by "Start with Windows") |
| `--check`      | show the cameras the Android phone reports                      |
| `--unregister` | remove the virtual camera and the autostart entry, delete its DLLs |

Files live in `%LOCALAPPDATA%\AndroidCameraGo` (runtime, filter DLL,
`androidcamera.log`) and `%APPDATA%\AndroidCameraGo\settings.json`. Stream
credentials are stored encrypted with DPAPI for the current user.

## Features

- Live preview with stream statistics (frame rate, bitrate from the phone, uptime).
- "In use" indicator: whether an application currently reads the virtual camera.
  Optionally the phone camera is paused while nobody uses it (10 s grace period).
- Automatic reconnect with backoff (2, 4, 8, then 10 s). The virtual camera stays
  registered meanwhile, so applications keep the device and only see a frozen picture.
- Phone card: model, Android version, battery and temperature (warning from 42 °C).
- Camera list read from the phone (`scrcpy --list-camera-sizes`), with a warning
  when the chosen camera does not offer the selected size or frame rate.
- Tray icon: show the window, start or stop, mirror, start with Windows, exit.
  Closing the window keeps the camera running in the tray (can be turned off).

## Development

The code is split into a portable core and a Windows backend:

| Part | Files |
|------|-------|
| Stream lifecycle: start/stop, reconnect, pause when unused, statistics | `camera.go` |
| State pushed to the page (`window.onMonitor`) | `monitor.go` |
| Settings, ffmpeg filters, iPhone URL, usbmux tunnel, phone parsing, previews | `prefs.go`, `usbmux.go`, `phone.go`, `frames.go` |
| adb/scrcpy and iPhone sources, ffmpeg, DirectShow filter | `backend_windows.go`, `process_windows.go` |
| Window, tray, phone monitor, startup | `gui_windows.go`, `tray_windows.go`, `phone_windows.go`, `main_windows.go` |

The camera talks to the platform only through `backend` (open the virtual
camera, run a source, persist settings), so the lifecycle is tested on any OS
with a fake backend:

```
go test -race ./...
```

## Known limitations

- Only 64-bit applications see the camera: there is no 32-bit filter build.
