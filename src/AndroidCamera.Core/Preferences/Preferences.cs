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
/// all the time, which in mixed light makes the picture drift between blue and yellow; Lock adapts only at the start of the stream.
/// </summary>
public static class WhiteBalanceChoice
{
    public const string Auto = "auto";
    public const string Lock = "lock";
    public const string Daylight = "daylight";
    public const string Cloudy = "cloudy";
    public const string Incandescent = "incandescent";
    public const string Fluorescent = "fluorescent";

    public static bool IsValid(string value) => value is Auto or Lock or Daylight or Cloudy or Incandescent or Fluorescent;
}

/// <summary>How the phone camera focuses (the scrcpy server's <c>camera_af</c>): continuously, or once at the start of the stream.</summary>
public static class FocusChoice
{
    public const string Continuous = "continuous";
    public const string Lock = "lock";

    public static bool IsValid(string value) => value is Continuous or Lock;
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
    /// <summary>One of <see cref="WhiteBalanceChoice"/>; Android only.</summary>
    public string WhiteBalance { get; init; } = WhiteBalanceChoice.Auto;
    /// <summary>One of <see cref="FocusChoice"/>; Android only.</summary>
    public string Focus { get; init; } = FocusChoice.Continuous;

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
    public Preferences StreamPart => this with { Reconnect = false, CloseToTray = false, Autostart = false };

    /// <summary>These preferences with the picture adjustments (zoom, mirror, brightness, contrast, saturation) taken from <paramref name="source"/>.</summary>
    public Preferences WithPicture(Preferences source) =>
        this with { Zoom = source.Zoom, Mirror = source.Mirror, Light = source.Light, Contrast = source.Contrast, Color = source.Color };

    /// <summary>Whether the two differ only in picture adjustments and settings that never affect the stream.</summary>
    public bool SameStreamExceptPicture(Preferences other) => StreamPart.WithPicture(other) == other.StreamPart;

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
               Between(Contrast, 50, 150) && Between(Color, 0, 200);
    }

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
