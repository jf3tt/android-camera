namespace AndroidCamera.Core;

/// <summary>User-facing texts (the same wording as the original application).</summary>
public static class Messages
{
    public const string AppTitle = "Android USB Camera";

    public const string Connecting = "Connecting to phone…";
    public const string Stopped = "Camera stopped";
    public const string StreamingFormat = "Streaming  ·  {0}  ·  {1} fps";
    public const string ErrorPrefix = "Error: ";
    public const string ReconnectingFormat = "Reconnecting in {0} s… ({1})";
    public const string Idle = "Paused: no application is using the camera";
    public const string NoCameras = "The phone reported no cameras.";
    public const string TrayHidden = "Android USB Camera keeps running here. Right-click the icon for options.";
    public const string TrayLost = "The phone stream was lost";
    public const string TrayHotFormat = "The phone is hot ({0:0.0} °C). Consider lowering the resolution or bitrate.";
    public const string TrayShow = "Show window";
    public const string TrayStart = "Start camera";
    public const string TrayStop = "Stop camera";
    public const string TrayMirror = "Mirror image";
    public const string TrayAutostart = "Start with Windows";
    public const string TrayExit = "Exit";
    public const string Unregistered = "The virtual camera has been removed from the system.";
    public const string Usage = "Usage: no arguments, --tray, --check or --unregister.";
    public const string CheckTitle = "Phone cameras";
    public const string CheckEmpty = "scrcpy printed nothing.";
    public const string CheckFailed = "Could not list the cameras";

    public const string InvalidPrefs = "Check the settings values.";
    public const string UnknownOp = "Unknown command.";
    public const string CameraBusy = "The virtual camera is already in use by another instance.";
    public const string NoFFmpeg = "ffmpeg.exe not found. Put it next to the program, add it to PATH or set its path in ANDROIDCAMERA_FFMPEG.";
    public const string NoAndroid = "No Android phone found. Connect it over USB and enable USB debugging";
    public const string NoStream = "The phone did not open the video stream";
    public const string AndroidStream = "The video stream from the phone was interrupted";
    public const string IPhoneStream = "The iPhone stream is unavailable. Open the camera app on the phone and check the stream address, username and password";
    public const string NoIPhone = "No iPhone found. Connect it over USB, unlock it and tap \"Trust\". The Apple Mobile Device service is required (iTunes or Apple Devices)";
    public const string BadUrl = "The stream address must start with http://, https:// or rtsp:// and include a host.";
    public const string StreamFinished = "The stream ended";
}
