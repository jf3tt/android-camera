using System.Collections.ObjectModel;
using System.Globalization;
using AndroidCamera.Core;
using CommunityToolkit.Mvvm.Input;

namespace AndroidCamera.ViewModels;

/// <summary>One entry of the camera ComboBox: "back", "front" or "id:N".</summary>
public sealed record CameraOption(string Key, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// The Source and Video quality sections of the controls panel next to the preview: the device, the phone camera, the
/// resolution, the frame rate and the bitrate. Changes apply after a short pause while the user keeps editing; a running
/// stream restarts with them (the session shows "Connecting" meanwhile) and keeps the virtual camera, so an application that
/// has it open shows the last picture for a moment and then the new stream. A new resolution or another kind of device needs a
/// new virtual camera, which such an application would see as a camera that stops, so those two are locked while an
/// application uses the camera (<see cref="CanChangeFormat"/>).
/// </summary>
public sealed partial class StreamViewModel : PreferencesEditor
{
    public static readonly TimeSpan ApplyDelay = TimeSpan.FromMilliseconds(400);

    /// <summary>After this long without seeing the new stream, the restart notice goes away anyway.</summary>
    public static readonly TimeSpan RestartNoticeLimit = TimeSpan.FromSeconds(20);

    public static readonly IReadOnlyList<string> SourceLabels = ["Android · USB", "iPhone · USB", "iPhone · Wi-Fi"];
    private static readonly string[] SourceKeys = [Sources.Android, Sources.IOSUsb, Sources.IOSWiFi];
    public static readonly IReadOnlyList<string> SizeLabels = ["1280 × 720 (720p)", "1920 × 1080 (1080p)"];
    private static readonly string[] SizeKeys = ["1280x720", "1920x1080"];
    public static readonly IReadOnlyList<string> FpsLabels = ["15 fps", "24 fps", "30 fps"];
    private static readonly string[] FpsKeys = ["15", "24", "30"];

    public const int RateMin = 2, RateMax = 16;

    private readonly Func<DateTimeOffset> _now;
    private CameraList? _cameraList;
    private ConsumerState _consumer = ConsumerState.NoCamera;
    private DateTimeOffset? _restartSince;
    private bool _restartLeftStreaming;

    public StreamViewModel(CameraSession session, TimeSpan? applyDelay = null, Func<DateTimeOffset>? now = null)
        : base(session, applyDelay ?? ApplyDelay)
    {
        _now = now ?? (() => DateTimeOffset.UtcNow);
        RebuildCameras();
    }

    protected override Preferences Merge(Preferences current, Preferences edited) => current.WithSourceAndQuality(edited);

    protected override string? Invalid(Preferences merged)
    {
        if (!merged.IsValid())
            return IsIPhone && !StreamUrl.TryParse(merged.Endpoint, out _) ? "" : Messages.InvalidPrefs; // the address field explains itself
        // A safety net for an edit made just before an application opened the camera: the controls are locked by then.
        if (IsCameraInUse && !merged.KeepsVirtualCamera(Session.Current)) return FormatLockedText;
        return null;
    }

    // ---- Source ----

    public int SourceIndex
    {
        get => Math.Max(0, Array.IndexOf(SourceKeys, Model.Source));
        set
        {
            if (value < 0 || value >= SourceKeys.Length) return; // a ComboBox reports -1 while its items change
            Change(nameof(SourceIndex), p => p with { Source = SourceKeys[value] },
                nameof(IsIPhone), nameof(IsAndroid), nameof(EndpointHelp), nameof(EndpointError), nameof(SourceSummary), nameof(QualitySummary),
                nameof(PhoneUnsupportedText), nameof(IsPhoneUnsupported));
        }
    }

    public bool IsIPhone => Model.Source != Sources.Android;
    public bool IsAndroid => !IsIPhone;

    public string EndpointHelp =>
        (Model.Source == Sources.IOSUsb ? "Connect the iPhone over USB. Windows needs the Apple Devices service. " : "Connect both devices to the same network. ") +
        "Open IP Camera Lite on the iPhone and paste the RTSP address from the app. Add a username and password to the address if needed; they are stored encrypted.";

    private string? _endpointText;
    /// <summary>The address as typed; it applies once it is valid.</summary>
    public string Endpoint
    {
        get => _endpointText ?? Model.Endpoint;
        set
        {
            if (Endpoint == value) return;
            _endpointText = value;
            OnPropertyChanged();
            Change(nameof(Endpoint), p => p with { Endpoint = value.Trim() }, nameof(EndpointError));
            OnPropertyChanged(nameof(EndpointError));
        }
    }

    /// <summary>Empty while the address is fine (or not needed).</summary>
    public string EndpointError => IsIPhone && !StreamUrl.TryParse(Model.Endpoint, out _) ? Messages.BadUrl : "";

    public ObservableCollection<CameraOption> Cameras { get; } = [];

    private CameraOption? _selectedCamera;
    public CameraOption? SelectedCamera
    {
        get => _selectedCamera;
        set
        {
            if (value is null || value.Key == _selectedCamera?.Key) return;
            _selectedCamera = value;
            OnPropertyChanged();
            if (value.Key.StartsWith("id:", StringComparison.Ordinal))
            {
                var id = value.Key[3..];
                var cam = _cameraList?.Cameras.FirstOrDefault(c => c.Id == id);
                Change(nameof(SelectedCamera), p => p with { CameraID = id, Lens = cam is { Facing: "back" or "front" } ? cam.Facing : p.Lens },
                    nameof(CameraHelp), nameof(CameraHelpWarning), nameof(SourceSummary));
            }
            else
            {
                Change(nameof(SelectedCamera), p => p with { CameraID = "", Lens = value.Key }, nameof(CameraHelp), nameof(CameraHelpWarning), nameof(SourceSummary));
            }
        }
    }

    public bool CamerasLoading => _cameraList?.Loading == true;

    private PhoneCamera? ChosenCamera =>
        _cameraList?.Cameras.FirstOrDefault(c => Model.CameraID != "" ? c.Id == Model.CameraID : c.Facing == Model.Lens);

    /// <summary>Why the chosen camera may not work, or its frame rates.</summary>
    public string CameraHelp
    {
        get
        {
            if (_cameraList is { Loading: true }) return "Reading the cameras from the phone…";
            if (_cameraList is { Error.Length: > 0 }) return _cameraList.Error;
            if (ChosenCamera is not { } c) return "";
            var issues = new List<string>();
            if (!c.Sizes.Contains(Model.Size)) issues.Add(Model.Size.Replace('x', '×') + " is not offered by this camera");
            if (!c.Fps.Contains(int.Parse(Model.FPS, CultureInfo.InvariantCulture))) issues.Add(Model.FPS + " fps is not offered by this camera");
            return (issues.Count > 0 ? string.Join("; ", issues) + ". " : "") + "Frame rates: " + string.Join(", ", c.Fps) + " fps.";
        }
    }

    public bool CameraHelpWarning
    {
        get
        {
            if (_cameraList is { Loading: true }) return false;
            if (_cameraList is { Error.Length: > 0 }) return true;
            return ChosenCamera is { } c && (!c.Sizes.Contains(Model.Size) || !c.Fps.Contains(int.Parse(Model.FPS, CultureInfo.InvariantCulture)));
        }
    }

    [RelayCommand]
    private void RefreshCameras() => Session.RefreshCameras();

    /// <summary>The collapsed Source header: "Android · back camera", "iPhone · Wi-Fi".</summary>
    public string SourceSummary => Model.Source switch
    {
        Sources.IOSUsb => "iPhone · USB",
        Sources.IOSWiFi => "iPhone · Wi-Fi",
        _ => "Android · " + (Model.CameraID != "" ? "camera " + Model.CameraID : Model.Lens == "front" ? "front camera" : "back camera"),
    };

    /// <summary>The camera of a phone with Android before 12 cannot be streamed (scrcpy has no camera source there).</summary>
    public const int MinAndroid = 12;

    private string _phoneAndroid = "";

    /// <summary>Why the connected Android phone cannot stream its camera; empty when it can (or no phone answers).</summary>
    public string PhoneUnsupportedText =>
        IsAndroid && AndroidMajor(_phoneAndroid) is { } v && v < MinAndroid
            ? $"This phone runs Android {_phoneAndroid}. Streaming its camera needs Android {MinAndroid} or later "
              + "(scrcpy: \"Camera mirroring is not supported before Android 12\")."
            : "";

    public bool IsPhoneUnsupported => PhoneUnsupportedText.Length > 0;

    /// <summary>The major version of an Android release string such as "11" or "8.1.0"; null if it is not one.</summary>
    public static int? AndroidMajor(string release)
    {
        var head = release.Split('.')[0].Trim();
        return int.TryParse(head, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    // ---- Video quality ----

    public int SizeIndex
    {
        get => Math.Max(0, Array.IndexOf(SizeKeys, Model.Size));
        set
        {
            if (value < 0 || value >= SizeKeys.Length) return;
            Change(nameof(SizeIndex), p => p with { Size = SizeKeys[value] }, nameof(CameraHelp), nameof(CameraHelpWarning), nameof(QualitySummary));
        }
    }

    public int FpsIndex
    {
        get => Math.Max(0, Array.IndexOf(FpsKeys, Model.FPS));
        set
        {
            if (value < 0 || value >= FpsKeys.Length) return;
            Change(nameof(FpsIndex), p => p with { FPS = FpsKeys[value] }, nameof(CameraHelp), nameof(CameraHelpWarning), nameof(QualitySummary));
        }
    }

    public double Rate
    {
        get => Model.Rate;
        set => Change(nameof(Rate), p => p with { Rate = Math.Clamp((int)Math.Round(value), RateMin, RateMax) }, nameof(RateText), nameof(QualitySummary));
    }

    public string RateText => $"{Model.Rate} Mbps";

    /// <summary>The collapsed Video quality header: "720p · 30 fps · 8 Mbps" (the bitrate only for Android).</summary>
    public string QualitySummary =>
        (Model.Size == "1920x1080" ? "1080p" : "720p") + " · " + Model.FPS + " fps" + (IsAndroid ? " · " + Model.Rate + " Mbps" : "");

    // ---- Changing them while streaming ----

    /// <summary>An application (Meet, Zoom, the Camera app) reads the virtual camera right now.</summary>
    public bool IsCameraInUse => _consumer == ConsumerState.InUse;

    /// <summary>The resolution and the device need a new virtual camera, so they change only while no application uses it.</summary>
    public bool CanChangeFormat => !IsCameraInUse;

    public string FormatLockedText =>
        "An app is using the camera. Close the camera there to change the device or the resolution: they need a new virtual camera, which the app would not pick up.";

    /// <summary>The stream is restarting with a change made here.</summary>
    public bool IsRestarting => _restartSince is not null;

    public string LiveChangeHelp => "The camera, frame rate and bitrate apply by restarting the stream; apps keep the camera and show the last picture for a moment.";

    protected override void OnApplied(Preferences old, Preferences next)
    {
        if (old.StreamPart == next.StreamPart || !Session.IsLive) return;
        _restartSince = _now();
        _restartLeftStreaming = false;
        OnPropertyChanged(nameof(IsRestarting));
    }

    protected override void OnState(MonitorState s)
    {
        if (s.Consumer != _consumer)
        {
            _consumer = s.Consumer;
            OnPropertyChanged(nameof(IsCameraInUse));
            OnPropertyChanged(nameof(CanChangeFormat));
        }
        if (_restartSince is { } since)
        {
            if (s.State != StreamState.Streaming) _restartLeftStreaming = true;
            var done = s.State is StreamState.Error or StreamState.Idle
                       || (s.State == StreamState.Streaming && _restartLeftStreaming)
                       || _now() - since > RestartNoticeLimit;
            if (done)
            {
                _restartSince = null;
                OnPropertyChanged(nameof(IsRestarting));
            }
        }
        var android = s.Phone?.Android ?? "";
        if (android != _phoneAndroid)
        {
            _phoneAndroid = android;
            OnPropertyChanged(nameof(PhoneUnsupportedText));
            OnPropertyChanged(nameof(IsPhoneUnsupported));
        }
        if (s.Cameras is not null && !ReferenceEquals(s.Cameras, _cameraList))
        {
            _cameraList = s.Cameras;
            RebuildCameras();
        }
    }

    protected override void OnLoaded()
    {
        _endpointText = null;
        RebuildCameras();
    }

    private void RebuildCameras()
    {
        var options = new List<CameraOption> { new("back", "Back (automatic)"), new("front", "Front (automatic)") };
        foreach (var c in _cameraList?.Cameras ?? [])
            options.Add(new CameraOption("id:" + c.Id, $"{Capitalize(c.Facing)} · camera {c.Id} · {c.Max.Replace('x', '×')}"));
        if (Model.CameraID != "" && !options.Any(o => o.Key == "id:" + Model.CameraID))
            options.Add(new CameraOption("id:" + Model.CameraID, "Camera " + Model.CameraID));
        var key = Model.CameraID != "" ? "id:" + Model.CameraID : Model.Lens;
        var current = options.FirstOrDefault(o => o.Key == key) ?? options[0];

        if (!Cameras.Select(o => o.Key).SequenceEqual(options.Select(o => o.Key)))
        {
            _selectedCamera = null;
            Cameras.Clear();
            foreach (var o in options) Cameras.Add(o);
        }
        _selectedCamera = Cameras.First(o => o.Key == current.Key);
        OnPropertyChanged(nameof(SelectedCamera));
        OnPropertyChanged(nameof(CamerasLoading));
        OnPropertyChanged(nameof(CameraHelp));
        OnPropertyChanged(nameof(CameraHelpWarning));
    }

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
