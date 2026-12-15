namespace AndroidCamera.Core;

/// <summary>A change of the preview: a new frame, or null to clear it.</summary>
public sealed record PictureChange(Thumbnail? Image);

/// <summary>The state the UI shows. Optional parts are null when unchanged since the previous state.</summary>
public sealed record MonitorState
{
    public StreamState State { get; init; }
    public string Status { get; init; } = "";
    public bool Busy { get; init; }
    public bool Live { get; init; }
    public ConsumerState Consumer { get; init; } = ConsumerState.NoCamera;
    /// <summary>Null while not streaming.</summary>
    public StreamStats? Stats { get; init; }
    /// <summary>Null when no phone answers.</summary>
    public PhoneInfo? Phone { get; init; }

    /// <summary>After a change.</summary>
    public Preferences? Settings { get; init; }
    /// <summary>After a change.</summary>
    public CameraList? Cameras { get; init; }
    public PictureChange? Picture { get; init; }
}

/// <summary>Builds successive <see cref="MonitorState"/>s, sending each optional part only when it changed.</summary>
public sealed class CameraMonitor
{
    private readonly RateMeter _meter = new();
    private long _seq = -1;
    private CameraList? _cams;
    private Thumbnail? _shown;

    /// <summary>
    /// A new picture is included only if <paramref name="allowPicture"/>; a cleared
    /// preview is always reported. <c>sentPicture</c> tells whether Picture carries a new frame.
    /// </summary>
    public (MonitorState State, bool SentPicture) Next(DateTimeOffset now, CameraController camera, PhoneInfo? phone, CameraList? cameras, bool allowPicture)
    {
        var st = camera.Status;
        var s = new MonitorState
        {
            State = st.State,
            Status = st.Text,
            Busy = camera.Busy,
            Live = camera.Live,
            Consumer = camera.Consumer,
            Phone = phone,
            Stats = _meter.Sample(now, camera.SinceUnixNanos, camera.FramesIn, camera.BytesIn),
        };
        var seq = camera.SettingsSequence;
        if (seq != _seq)
        {
            _seq = seq;
            s = s with { Settings = camera.Current };
        }
        if (!ReferenceEquals(cameras, _cams))
        {
            _cams = cameras;
            s = s with { Cameras = cameras };
        }
        var sent = false;
        var t = camera.Preview;
        if (!ReferenceEquals(t, _shown) && (allowPicture || t is null))
        {
            _shown = t;
            s = s with { Picture = new PictureChange(t) };
            sent = t is not null;
        }
        return (s, sent);
    }
}
