namespace AndroidCamera.Core;

public enum CameraError
{
    Other,
    InvalidPrefs,
    UnknownOp,
    CameraBusy,
    NoFFmpeg,
    NoAndroid,
    NoStream,
    AndroidStream,
    IPhoneStream,
    NoIPhone,
    BadUrl,
    StreamFinished,
}

/// <summary>An error whose message is shown to the user as is.</summary>
public sealed class CameraException : Exception
{
    public CameraError Kind { get; }

    public CameraException(CameraError kind, string message, Exception? inner = null) : base(message, inner) => Kind = kind;

    public static CameraException Of(CameraError kind) => new(kind, BaseMessage(kind));

    /// <summary>The standard message followed by details in parentheses.</summary>
    public static CameraException WithDetail(CameraError kind, string detail) => new(kind, $"{BaseMessage(kind)} ({detail})");

    /// <summary>The standard message followed by a quoted diagnostic line.</summary>
    public static CameraException WithLine(CameraError kind, string line) => new(kind, $"{BaseMessage(kind)}: {line}");

    public static string BaseMessage(CameraError kind) => kind switch
    {
        CameraError.InvalidPrefs => Messages.InvalidPrefs,
        CameraError.UnknownOp => Messages.UnknownOp,
        CameraError.CameraBusy => Messages.CameraBusy,
        CameraError.NoFFmpeg => Messages.NoFFmpeg,
        CameraError.NoAndroid => Messages.NoAndroid,
        CameraError.NoStream => Messages.NoStream,
        CameraError.AndroidStream => Messages.AndroidStream,
        CameraError.IPhoneStream => Messages.IPhoneStream,
        CameraError.NoIPhone => Messages.NoIPhone,
        CameraError.BadUrl => Messages.BadUrl,
        CameraError.StreamFinished => Messages.StreamFinished,
        _ => "Unknown error",
    };

    /// <summary>False for problems that waiting cannot fix.</summary>
    public static bool IsRetryable(Exception error) =>
        error is not CameraException { Kind: CameraError.NoFFmpeg or CameraError.BadUrl or CameraError.InvalidPrefs };
}
