# Third-party notices

Android USB Camera is MIT-licensed (see [LICENSE](LICENSE)). It includes, modifies or depends on the
components below; each keeps its own licence.

## Bundled in the app, the zip and Setup.exe

| Component | Use | Licence | Licence text |
|---|---|---|---|
| [scrcpy](https://github.com/Genymobile/scrcpy) 5.0.1 (adb, scrcpy client and server) | Android capture. The official `scrcpy-win64-v5.0.1.zip` is embedded; the server is rebuilt with `third_party/scrcpy/camera-controls.patch` | Apache License 2.0 | `licenses/scrcpy-LICENSE.txt` in the release (from the scrcpy zip) |
| Android platform-tools (`adb.exe`, `AdbWinApi.dll`, `AdbWinUsbApi.dll`), shipped inside the scrcpy zip | USB connection to the phone | Apache License 2.0 | as distributed with scrcpy |
| [softcam](https://github.com/tshino/softcam) at `fa38d892` with `third_party/softcam/softcam.patch` (`AndroidUSB.dll`) | DirectShow camera for Windows 10 and the iPhone path | MIT | [third_party/softcam/LICENSE.txt](third_party/softcam/LICENSE.txt) |
| Microsoft [Windows-Camera VirtualCamera sample](https://github.com/microsoft/Windows-Camera/tree/626f8b19c5f367602f2e89c6b314573d3776c9df/Samples/VirtualCamera) (adapted in `src/AndroidCamera.VirtualCamera`) | Windows 11 Media Foundation camera source | MIT | [src/AndroidCamera.VirtualCamera/LICENSE-Microsoft.txt](src/AndroidCamera.VirtualCamera/LICENSE-Microsoft.txt) (`LICENSE-CameraSource.txt` in the release) |
| [Font Awesome Free](https://fontawesome.com) camera icon | App and installer icon | CC BY 4.0 (icons) | [assets/icons/Font-Awesome-LICENSE.txt](assets/icons/Font-Awesome-LICENSE.txt) |
| [Windows Implementation Libraries](https://github.com/microsoft/wil) (headers, build time) | C++ camera source | MIT | NuGet package `Microsoft.Windows.ImplementationLibrary` |

The [MediaPipe landscape selfie segmentation model](https://huggingface.co/onnx-community/mediapipe_selfie_segmentation_landscape/blob/c648b10/onnx/model.onnx) by Google, converted to ONNX by the ONNX Community, supplies the offline person mask. The bundled file is unmodified (SHA256 `7a0adcfdb1715d3b0ff0f61486d8a181c33f4a208343a5abfccbc6540e872d24`). It is distributed under the [Apache License 2.0](third_party/selfie-segmentation/LICENSE.txt).

The [Ultra-Light-Fast-Generic-Face-Detector-1MB](https://github.com/Linzaer/Ultra-Light-Fast-Generic-Face-Detector-1MB/blob/dffdddda9794a50607cba8f318507a28c1c27cab/models/onnx/version-RFB-320.onnx) RFB-320 model by Linzaer finds faces for auto framing, offline. The bundled file (`Models/face-detection-rfb-320.onnx`) is the unmodified `version-RFB-320.onnx` (SHA256 `34cd7e60aeff28744c657de7a3dc64e872d506741de66987f3426f2b79f88017`). It is distributed under the [MIT License](third_party/face-detection/LICENSE.txt) (`licenses/face-detection/LICENSE.txt` in the release).

## NuGet packages (included in the self-contained build)

| Package | Licence |
|---|---|
| CommunityToolkit.Mvvm, CommunityToolkit.WinUI.Controls.SettingsControls | MIT |
| H.NotifyIcon.WinUI | MIT |
| Microsoft.ML.OnnxRuntime.Managed and ONNX Runtime from the Windows App SDK | [MIT](https://github.com/microsoft/onnxruntime/blob/v1.23.2/LICENSE), notices shipped in `licenses/onnxruntime` |
| Vortice.Direct3D11, Vortice.MediaFoundation | MIT |
| Serilog.Extensions.Logging, Serilog.Sinks.File | Apache License 2.0 |
| Microsoft.Extensions.DependencyInjection, Microsoft.Extensions.Logging, System.Security.Cryptography.ProtectedData, .NET runtime | MIT |
| Microsoft.WindowsAppSDK (Windows App SDK runtime), Microsoft.Windows.SDK.BuildTools | Microsoft Software License Terms (redistributable) |

Test-only packages (xUnit, Microsoft.NET.Test.Sdk) are not shipped.

## Used but not shipped

- **ffmpeg** is not bundled. The iPhone path and the fallback decoder run an `ffmpeg.exe` the user provides
  (LGPL/GPL, depending on the build the user installs).
- **Inno Setup** 6.7 builds `Setup.exe` (Inno Setup License; installers built with it may be distributed freely).
- **Apple Mobile Device Service** (iTunes or Apple Devices) is used for the iPhone over USB, if installed.
