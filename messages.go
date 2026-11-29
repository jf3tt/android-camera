package main

// userError is an error whose text is shown to the user as is.
type userError string

func (e userError) Error() string { return string(e) }

const appTitle = "Android USB Camera"

// User-facing texts.
const (
	msgConnecting     = "Connecting to phone…"
	msgStopped        = "Camera stopped"
	msgStreaming      = "Streaming  ·  %s  ·  %s fps"
	msgErrorPrefix    = "Error: "
	msgReconnecting   = "Reconnecting in %d s… (%s)"
	msgIdle           = "Paused: no application is using the camera"
	msgNoCameras      = "The phone reported no cameras."
	msgTrayHidden     = "Android USB Camera keeps running here. Right-click the icon for options."
	msgTrayLost       = "The phone stream was lost"
	msgTrayHot        = "The phone is hot (%.1f °C). Consider lowering the resolution or bitrate."
	msgTrayShow       = "Show window"
	msgTrayStart      = "Start camera"
	msgTrayStop       = "Stop camera"
	msgTrayMirror     = "Mirror image"
	msgTrayAutostart  = "Start with Windows"
	msgTrayExit       = "Exit"
	msgUnregistered   = "The virtual camera has been removed from the system."
	msgUsage          = "Usage: no arguments, --tray, --check or --unregister."
	msgCheckTitle     = "Phone cameras"
	msgCheckEmpty     = "scrcpy printed nothing."
	msgCheckFailed    = "Could not list the cameras"
	msgWebView        = "The application window requires the Microsoft Edge WebView2 Runtime."
	errInvalidPrefs   = userError("Check the settings values.")
	errUnknownOp      = userError("Unknown command.")
	errCameraBusy     = userError("The virtual camera is already in use by another instance.")
	errNoFFmpeg       = userError("ffmpeg.exe not found. Put it next to the program, add it to PATH or set its path in ANDROIDCAMERA_FFMPEG.")
	errNoAndroid      = userError("No Android phone found. Connect it over USB and enable USB debugging")
	errNoStream       = userError("The phone did not open the video stream")
	errAndroidStream  = userError("The video stream from the phone was interrupted")
	errIPhoneStream   = userError("The iPhone stream is unavailable. Open the camera app on the phone and check the stream address, username and password")
	errNoIPhone       = userError("No iPhone found. Connect it over USB, unlock it and tap \"Trust\". The Apple Mobile Device service is required (iTunes or Apple Devices)")
	errBadURL         = userError("The stream address must start with http://, https:// or rtsp:// and include a host.")
	errStreamFinished = userError("The stream ended")
)
