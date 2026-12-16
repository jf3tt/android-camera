using System.Globalization;

namespace AndroidCamera.Core;

/// <summary>Which decoder turns the Android H.264 stream into frames. (The iPhone path always uses ffmpeg.)</summary>
public static class DecoderChoice
{
    /// <summary>Media Foundation (hardware where available); ffmpeg if it fails.</summary>
    public const string Auto = "auto";
    public const string MediaFoundation = "mediafoundation";
    public const string FFmpeg = "ffmpeg";

    public static bool IsValid(string value) => value is Auto or MediaFoundation or FFmpeg;
}

/// <summary>
/// How the phone camera sets white balance (the scrcpy server's <c>camera_awb</c>, a patch of ours). Auto lets the phone adapt
/// all the time, which in mixed light makes the picture drift between blue and yellow; Lock adapts briefly, then keeps the colours;
/// the presets and Manual (a colour temperature, <see cref="Preferences.WhiteBalanceKelvin"/>) never adapt.
/// </summary>
public static class WhiteBalanceChoice
{
    public const string Auto = "auto";
    public const string Lock = "lock";
    public const string Daylight = "daylight";
    public const string Cloudy = "cloudy";
    public const string Shade = "shade";
    public const string Twilight = "twilight";
    public const string Incandescent = "incandescent";
    public const string Fluorescent = "fluorescent";
    public const string WarmFluorescent = "warm-fluorescent";
    public const string Manual = "manual";

    public const int MinKelvin = 2000, MaxKelvin = 10000;

    public static IReadOnlyList<string> All { get; } =
        [Auto, Lock, Daylight, Cloudy, Shade, Twilight, Incandescent, Fluorescent, WarmFluorescent, Manual];

    public static bool IsValid(string value) => All.Contains(value);
}

/// <summary>
/// How the phone camera focuses (the scrcpy server's <c>camera_af</c>): continuously, continuously until it has focused and then
/// locked, or at a fixed distance (<see cref="Preferences.FocusPosition"/>).
/// </summary>
public static class FocusChoice
{
    public const string Continuous = "continuous";
    public const string Lock = "lock";
    public const string Manual = "manual";

    public static IReadOnlyList<string> All { get; } = [Continuous, Lock, Manual];

    public static bool IsValid(string value) => All.Contains(value);
}

public static class Sources
{
    public const string Android = "android";
    public const string IOSWiFi = "ios-wifi";
    public const string IOSUsb = "ios-usb";
}

/// <summary>
/// The user-editable configuration. Property names are the keys of settings.json
/// and are compatible with the file written by the previous (Go) version.
/// </summary>
public sealed record Preferences
{
    public string Source { get; init; } = Sources.Android;
    public string Endpoint { get; init; } = "";
    public string Lens { get; init; } = "back";
    public string Size { get; init; } = "1280x720";
    public string FPS { get; init; } = "30";
    /// <summary>A specific phone camera; empty picks one by <see cref="Lens"/>.</summary>
    public string CameraID { get; init; } = "";
    public int Rate { get; init; } = 8;
    /// <summary>One of <see cref="DecoderChoice"/>; only the Android source uses it.</summary>
    public string Decoder { get; init; } = DecoderChoice.Auto;
    public int Zoom { get; init; } = 100;
    public int Light { get; init; }
    public int Contrast { get; init; } = 100;
    public int Color { get; init; } = 100;
    public bool Mirror { get; init; }
    public bool ImageStabilization { get; init; }
    public bool BackgroundBlur { get; init; }
    public int BlurStrength { get; init; } = 50;
    /// <summary>Auto framing: crop and zoom so the people in view stay centred (applied by this app, see <see cref="Video.AutoFraming"/>).</summary>
    public bool AutoFraming { get; init; }
    /// <summary>How closely auto framing frames people: 0 loosely, 100 as close as the minimum margin allows.</summary>
    public int FramingTightness { get; init; } = 50;
    /// <summary>How fast the auto framing crop follows: 0 slowest and smoothest, 100 fastest.</summary>
    public int FramingSpeed { get; init; } = 50;
    /// <summary>The largest magnification auto framing adds on top of <see cref="Zoom"/>, in percent.</summary>
    public int FramingMaxZoom { get; init; } = 200;
    /// <summary>One of <see cref="WhiteBalanceChoice"/>; Android only.</summary>
    public string WhiteBalance { get; init; } = WhiteBalanceChoice.Auto;
    /// <summary>Colour temperature for <see cref="WhiteBalanceChoice.Manual"/>, in kelvin.</summary>
    public int WhiteBalanceKelvin { get; init; } = 5000;
    /// <summary>One of <see cref="FocusChoice"/>; Android only.</summary>
    public string Focus { get; init; } = FocusChoice.Continuous;
    /// <summary>Lens position for <see cref="FocusChoice.Manual"/>: 0 is infinity, 100 the closest distance.</summary>
    public int FocusPosition { get; init; } = 30;
    /// <summary>Lock the phone camera's auto-exposure. Android only.</summary>
    public bool ExposureLocked { get; init; }

    /// <summary>Retry after the stream is lost.</summary>
    public bool Reconnect { get; init; } = true;
    /// <summary>Stop the phone stream while no application uses the camera.</summary>
    public bool PauseIdle { get; init; }
    /// <summary>Closing the window keeps the camera running in the tray.</summary>
    public bool CloseToTray { get; init; } = true;
    /// <summary>Start with Windows (mirrors the registry Run entry).</summary>
    public bool Autostart { get; init; }

    public static Preferences Defaults { get; } = new();

    /// <summary>Drops the fields that do not affect a running stream, so changing them does not restart it.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Preferences StreamPart => (this with { Reconnect = false, CloseToTray = false, Autostart = false, ImageStabilization = false })
        .WithAutoFraming(Defaults);

    /// <summary>
    /// These preferences with auto framing taken from <paramref name="source"/>. Auto framing is applied to the decoded frames
    /// as they are delivered, so like the app-only settings it is not part of <see cref="StreamPart"/> and never restarts the stream.
    /// </summary>
    public Preferences WithAutoFraming(Preferences source) =>
        this with
        {
            AutoFraming = source.AutoFraming, FramingTightness = source.FramingTightness,
            FramingSpeed = source.FramingSpeed, FramingMaxZoom = source.FramingMaxZoom,
        };

    /// <summary>These preferences with the picture adjustments (zoom, mirror, brightness, contrast, saturation) taken from <paramref name="source"/>.</summary>
    public Preferences WithPicture(Preferences source) =>
        this with { Zoom = source.Zoom, Mirror = source.Mirror, Light = source.Light, Contrast = source.Contrast, Color = source.Color };

    /// <summary>These preferences with the phone camera controls taken from <paramref name="source"/>.</summary>
    public Preferences WithCameraControls(Preferences source) =>
        this with
        {
            WhiteBalance = source.WhiteBalance, WhiteBalanceKelvin = source.WhiteBalanceKelvin,
            Focus = source.Focus, FocusPosition = source.FocusPosition,
            ExposureLocked = source.ExposureLocked,
        };

    /// <summary>Copies picture adjustments, background blur and phone camera controls.</summary>
    public Preferences WithPanel(Preferences source) => WithPicture(source).WithCameraControls(source) with
    {
        ImageStabilization = source.ImageStabilization, BackgroundBlur = source.BackgroundBlur, BlurStrength = source.BlurStrength,
    };

    /// <summary>
    /// These preferences with the source and the video quality taken from <paramref name="source"/>: the device, its address,
    /// the phone camera, resolution, frame rate and bitrate. The controls panel edits these next to the picture adjustments;
    /// unlike those, a change restarts a running stream.
    /// </summary>
    public Preferences WithSourceAndQuality(Preferences source) =>
        this with
        {
            Source = source.Source, Endpoint = source.Endpoint, Lens = source.Lens, CameraID = source.CameraID,
            Size = source.Size, FPS = source.FPS, Rate = source.Rate,
        };

    /// <summary>
    /// Whether a running stream can switch from <paramref name="old"/> to these preferences while keeping the virtual camera that
    /// applications have open. A new resolution or a different kind of device needs a new virtual camera, which an application
    /// that uses it sees as a camera that stops (Google Meet keeps showing the last frame until the camera is reopened).
    /// </summary>
    public bool KeepsVirtualCamera(Preferences old) => Size == old.Size && Source == old.Source;

    /// <summary>Whether the two differ only in picture adjustments and settings that never affect the stream.</summary>
    public bool SameStreamExceptPicture(Preferences other) => StreamPart.WithPicture(other) == other.StreamPart;

    /// <summary>Whether the two differ only in phone camera controls and settings that never affect the stream.</summary>
    public bool SameStreamExceptCameraControls(Preferences other) => StreamPart.WithCameraControls(other) == other.StreamPart;

    /// <summary>Whether the two differ only in what the panel edits (see <see cref="WithPanel"/>) and settings that never affect the stream.</summary>
    public bool SameStreamExceptPanel(Preferences other) => StreamPart.WithPanel(other.StreamPart) == other.StreamPart;

    /// <summary>
    /// The <c>camera_awb</c> value for the scrcpy server: the choice, or <c>manual:K</c> with the colour temperature.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string ServerWhiteBalance => WhiteBalance == WhiteBalanceChoice.Manual
        ? "manual:" + WhiteBalanceKelvin.ToString(CultureInfo.InvariantCulture) : WhiteBalance;

    /// <summary>The <c>camera_af</c> value for the scrcpy server: the choice, or <c>manual:N</c> with the lens position.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string ServerFocus => Focus == FocusChoice.Manual ? "manual:" + FocusPosition.ToString(CultureInfo.InvariantCulture) : Focus;

    public bool IsValid()
    {
        switch (Source)
        {
            case Sources.Android:
                break;
            case Sources.IOSWiFi:
            case Sources.IOSUsb:
                if (!StreamUrl.TryParse(Endpoint, out _)) return false;
                break;
            default:
                return false;
        }
        if (!FrameSize.TryParse(Size, out _)) return false;
        if (!IsValidCameraId(CameraID) || !DecoderChoice.IsValid(Decoder)) return false;
        if (!WhiteBalanceChoice.IsValid(WhiteBalance) || !FocusChoice.IsValid(Focus)) return false;
        return (Lens is "front" or "back") &&
               (FPS is "15" or "24" or "30") &&
               Between(Rate, 2, 16) && Between(Zoom, 100, 300) && Between(Light, -50, 50) &&
               Between(Contrast, 50, 150) && Between(Color, 0, 200) && Between(BlurStrength, 1, 100) &&
               Between(FramingTightness, 0, 100) && Between(FramingSpeed, 0, 100) && Between(FramingMaxZoom, MinFramingMaxZoom, MaxFramingMaxZoom) &&
               Between(WhiteBalanceKelvin, WhiteBalanceChoice.MinKelvin, WhiteBalanceChoice.MaxKelvin) && Between(FocusPosition, 0, 100);
    }

    /// <summary>The range of <see cref="FramingMaxZoom"/>, in percent.</summary>
    public const int MinFramingMaxZoom = 120, MaxFramingMaxZoom = 300;

    private static bool Between(int v, int lo, int hi) => v >= lo && v <= hi;

    public static bool IsValidCameraId(string id)
    {
        if (id.Length > 3) return false;
        foreach (var c in id)
            if (c < '0' || c > '9') return false;
        return true;
    }

    /// <summary>
    /// Builds the ffmpeg filter chain. Every source is letterboxed rather than
    /// stretched, so a phone that ignores the requested size or aspect ratio
    /// still produces an undistorted picture.
    /// </summary>
    public string BuildFilters(FrameSize size)
    {
        var inv = CultureInfo.InvariantCulture;
        var list = new List<string>();
        if (Source != Sources.Android) list.Add("fps=" + FPS); // the Android server already limits fps
        if (Zoom != 100)
            list.Add(string.Create(inv, $"crop=trunc(iw*100/{Zoom}/2)*2:trunc(ih*100/{Zoom}/2)*2"));
        if (Mirror) list.Add("hflip");
        if (Light != 0 || Contrast != 100 || Color != 100)
            list.Add(string.Create(inv, $"eq=brightness={Light / 100.0:0.00}:contrast={Contrast / 100.0:0.00}:saturation={Color / 100.0:0.00}"));
        list.Add(string.Create(inv, $"scale={size.Width}:{size.Height}:force_original_aspect_ratio=decrease:force_divisible_by=2:flags=fast_bilinear"));
        list.Add(string.Create(inv, $"pad={size.Width}:{size.Height}:(ow-iw)/2:(oh-ih)/2"));
        return string.Join(",", list);
    }
}
