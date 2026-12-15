using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using AndroidCamera.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AndroidCamera.ViewModels;

/// <summary>One entry of the camera ComboBox: "back", "front" or "id:N".</summary>
public sealed record CameraOption(string Key, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// The settings page: the stream and the app. Every change applies immediately (after a short pause while
/// the user keeps editing), so each setting is a ToggleSwitch, slider or list. The picture adjustments
/// belong to <see cref="PictureViewModel"/> (the panel next to the preview) and are never changed here.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    public static readonly TimeSpan ApplyDelay = TimeSpan.FromMilliseconds(400);

    public static readonly IReadOnlyList<string> SourceLabels = ["Android · USB", "iPhone · USB", "iPhone · Wi-Fi"];
    private static readonly string[] SourceKeys = [Sources.Android, Sources.IOSUsb, Sources.IOSWiFi];
    public static readonly IReadOnlyList<string> SizeLabels = ["1280 × 720", "1920 × 1080"];
    private static readonly string[] SizeKeys = ["1280x720", "1920x1080"];
    private static readonly string[] FpsKeys = ["15", "24", "30"];

    public static readonly IReadOnlyList<string> DecoderLabels = ["Automatic (Media Foundation, ffmpeg as fallback)", "Media Foundation (hardware)", "ffmpeg"];
    private static readonly string[] DecoderKeys = [DecoderChoice.Auto, DecoderChoice.MediaFoundation, DecoderChoice.FFmpeg];

    public static readonly IReadOnlyList<string> WhiteBalanceLabels =
        ["Automatic", "Lock after start", "Daylight", "Cloudy", "Incandescent", "Fluorescent"];
    private static readonly string[] WhiteBalanceKeys =
        [WhiteBalanceChoice.Auto, WhiteBalanceChoice.Lock, WhiteBalanceChoice.Daylight, WhiteBalanceChoice.Cloudy, WhiteBalanceChoice.Incandescent, WhiteBalanceChoice.Fluorescent];
    public static readonly IReadOnlyList<string> FocusLabels = ["Continuous", "Lock after start"];
    private static readonly string[] FocusKeys = [FocusChoice.Continuous, FocusChoice.Lock];

    private readonly CameraSession _session;
    private readonly TimeSpan _delay;
    private Preferences _model;
    private CameraList? _cameraList;
    private CancellationTokenSource? _pending;
    private bool _disposed;

    public SettingsViewModel(CameraSession session, TimeSpan? applyDelay = null)
    {
        _session = session;
        _delay = applyDelay ?? ApplyDelay;
        _model = session.Current;
        _endpoint = _model.Endpoint;
        RebuildCameras();
        session.Updated += OnUpdated;
    }

    // ---- Stream ----

    public int SourceIndex
    {
        get => Math.Max(0, Array.IndexOf(SourceKeys, _model.Source));
        set
        {
            if (value < 0 || value >= SourceKeys.Length) return; // a ComboBox reports -1 while its items change
            Change(nameof(SourceIndex), p => p with { Source = SourceKeys[value] }, nameof(IsIPhone), nameof(IsAndroid), nameof(EndpointHelp), nameof(EndpointError));
        }
    }

    public bool IsIPhone => _model.Source != Sources.Android;
    public bool IsAndroid => !IsIPhone;

    public string EndpointHelp =>
        (_model.Source == Sources.IOSUsb ? "Connect the iPhone over USB. Windows needs the Apple Devices service. " : "Connect both devices to the same network. ") +
        "Open IP Camera Lite on the iPhone and paste the RTSP address from the app. Add a username and password to the address if needed; they are stored encrypted.";

    private string _endpoint = "";
    /// <summary>The address as typed; it applies once it is valid.</summary>
    public string Endpoint
    {
        get => _endpoint;
        set
        {
            if (_endpoint == value) return;
            _endpoint = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EndpointError));
            Change(nameof(Endpoint), p => p with { Endpoint = value.Trim() });
        }
    }

    /// <summary>Empty while the address is fine (or not needed).</summary>
    public string EndpointError => IsIPhone && !StreamUrl.TryParse(_model.Endpoint, out _) ? Messages.BadUrl : "";

    public int SizeIndex
    {
        get => Math.Max(0, Array.IndexOf(SizeKeys, _model.Size));
        set
        {
            if (value < 0 || value >= SizeKeys.Length) return;
            Change(nameof(SizeIndex), p => p with { Size = SizeKeys[value] }, nameof(CameraHelp), nameof(CameraHelpWarning));
        }
    }

    public int FpsIndex
    {
        get => Math.Max(0, Array.IndexOf(FpsKeys, _model.FPS));
        set
        {
            if (value < 0 || value >= FpsKeys.Length) return;
            Change(nameof(FpsIndex), p => p with { FPS = FpsKeys[value] }, nameof(CameraHelp), nameof(CameraHelpWarning));
        }
    }

    public int DecoderIndex
    {
        get => Math.Max(0, Array.IndexOf(DecoderKeys, _model.Decoder));
        set
        {
            if (value < 0 || value >= DecoderKeys.Length) return;
            Change(nameof(DecoderIndex), p => p with { Decoder = DecoderKeys[value] });
        }
    }

    public int WhiteBalanceIndex
    {
        get => Math.Max(0, Array.IndexOf(WhiteBalanceKeys, _model.WhiteBalance));
        set
        {
            if (value < 0 || value >= WhiteBalanceKeys.Length) return;
            Change(nameof(WhiteBalanceIndex), p => p with { WhiteBalance = WhiteBalanceKeys[value] });
        }
    }

    public int FocusIndex
    {
        get => Math.Max(0, Array.IndexOf(FocusKeys, _model.Focus));
        set
        {
            if (value < 0 || value >= FocusKeys.Length) return;
            Change(nameof(FocusIndex), p => p with { Focus = FocusKeys[value] });
        }
    }

    public double Rate
    {
        get => _model.Rate;
        set => Change(nameof(Rate), p => p with { Rate = (int)Math.Round(value) }, nameof(RateText));
    }

    public string RateText => $"{_model.Rate} Mbps";

    public bool Reconnect { get => _model.Reconnect; set => Change(nameof(Reconnect), p => p with { Reconnect = value }); }
    public bool PauseIdle { get => _model.PauseIdle; set => Change(nameof(PauseIdle), p => p with { PauseIdle = value }); }

    // ---- Cameras ----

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
                Change(nameof(SelectedCamera), p => p with { CameraID = id, Lens = cam is { Facing: "back" or "front" } ? cam.Facing : p.Lens }, nameof(CameraHelp), nameof(CameraHelpWarning));
            }
            else
            {
                Change(nameof(SelectedCamera), p => p with { CameraID = "", Lens = value.Key }, nameof(CameraHelp), nameof(CameraHelpWarning));
            }
        }
    }

    public bool CamerasLoading => _cameraList?.Loading == true;

    private PhoneCamera? ChosenCamera =>
        _cameraList?.Cameras.FirstOrDefault(c => _model.CameraID != "" ? c.Id == _model.CameraID : c.Facing == _model.Lens);

    /// <summary>Why the chosen camera may not work, or its frame rates.</summary>
    public string CameraHelp
    {
        get
        {
            if (_cameraList is { Loading: true }) return "Reading the cameras from the phone…";
            if (_cameraList is { Error.Length: > 0 }) return _cameraList.Error;
            if (ChosenCamera is not { } c) return "";
            var issues = new List<string>();
            if (!c.Sizes.Contains(_model.Size)) issues.Add(_model.Size.Replace('x', '×') + " is not offered by this camera");
            if (!c.Fps.Contains(int.Parse(_model.FPS, CultureInfo.InvariantCulture))) issues.Add(_model.FPS + " fps is not offered by this camera");
            return (issues.Count > 0 ? string.Join("; ", issues) + ". " : "") + "Frame rates: " + string.Join(", ", c.Fps) + " fps.";
        }
    }

    public bool CameraHelpWarning
    {
        get
        {
            if (_cameraList is { Loading: true }) return false;
            if (_cameraList is { Error.Length: > 0 }) return true;
            return ChosenCamera is { } c && (!c.Sizes.Contains(_model.Size) || !c.Fps.Contains(int.Parse(_model.FPS, CultureInfo.InvariantCulture)));
        }
    }

    [RelayCommand]
    private void RefreshCameras() => _session.RefreshCameras();

    private void RebuildCameras()
    {
        var options = new List<CameraOption> { new("back", "Back (automatic)"), new("front", "Front (automatic)") };
        foreach (var c in _cameraList?.Cameras ?? [])
            options.Add(new CameraOption("id:" + c.Id, $"{Capitalize(c.Facing)} · camera {c.Id} · {c.Max.Replace('x', '×')}"));
        if (_model.CameraID != "" && !options.Any(o => o.Key == "id:" + _model.CameraID))
            options.Add(new CameraOption("id:" + _model.CameraID, "Camera " + _model.CameraID));
        var key = _model.CameraID != "" ? "id:" + _model.CameraID : _model.Lens;
        var current = options.First(o => o.Key == key);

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

    // ---- App ----

    public bool CloseToTray { get => _model.CloseToTray; set => Change(nameof(CloseToTray), p => p with { CloseToTray = value }); }
    public bool Autostart { get => _model.Autostart; set => Change(nameof(Autostart), p => p with { Autostart = value }); }

    // ---- Status ----

    [ObservableProperty] private string _error = "";
    public bool HasError => Error.Length > 0;
    partial void OnErrorChanged(string value) => OnPropertyChanged(nameof(HasError));

    // ---- Applying ----

    private bool _syncing;
    private bool _dirty;

    private void Change(string name, Func<Preferences, Preferences> update, params string[] alsoChanged)
    {
        if (_syncing) return;
        var next = update(_model);
        if (next == _model) return;
        _model = next;
        OnPropertyChanged(name);
        foreach (var n in alsoChanged) OnPropertyChanged(n);
        ScheduleApply();
    }

    private void ScheduleApply()
    {
        _dirty = true;
        _pending?.Cancel();
        _pending?.Dispose();
        var cts = _pending = new CancellationTokenSource();
        _ = ApplyAfterDelayAsync(cts.Token);
    }

    private async Task ApplyAfterDelayAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(_delay, ct);
            await ApplyNowAsync();
        }
        catch (OperationCanceledException) { /* superseded by a newer edit */ }
    }

    /// <summary>Applies the current values now. Invalid values (an unfinished address) are not applied.</summary>
    public async Task ApplyNowAsync()
    {
        var model = _model.WithPicture(_session.Current); // the picture panel owns those
        _dirty = false;
        if (!model.IsValid())
        {
            _dirty = true; // nothing was applied; do not let a pushed state overwrite the edit
            Error = IsIPhone && !StreamUrl.TryParse(model.Endpoint, out _) ? "" : Messages.InvalidPrefs; // the address field explains itself
            return;
        }
        try
        {
            // Merged into the settings as they are when applied, so a picture change made meanwhile is kept.
            await _session.UpdateAsync(current => model.WithPicture(current));
            Error = "";
        }
        catch (Exception e) when (e is CameraException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Error = e.Message;
        }
    }

    /// <summary>Returns every setting on this page to its default and applies them; the picture adjustments are kept.</summary>
    [RelayCommand]
    private async Task ResetAsync()
    {
        _pending?.Cancel();
        LoadFrom(Preferences.Defaults.WithPicture(_session.Current));
        await ApplyNowAsync();
    }

    private void OnUpdated(MonitorState s)
    {
        if (_disposed) return;
        // A pushed state (after our own apply, or a change made in the tray) must not overwrite an edit that is not applied yet.
        if (s.Settings is not null && !_dirty && s.Settings != _model) LoadFrom(s.Settings);
        else if (s.Settings is not null) _model = _model.WithPicture(s.Settings); // keep the picture part current without touching an edit
        if (s.Cameras is not null && !ReferenceEquals(s.Cameras, _cameraList))
        {
            _cameraList = s.Cameras;
            RebuildCameras();
        }
    }

    private void LoadFrom(Preferences p)
    {
        _syncing = true;
        try
        {
            _model = p;
            _endpoint = p.Endpoint;
            RebuildCameras();
            OnPropertyChanged(string.Empty); // every property
        }
        finally
        {
            _syncing = false;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _session.Updated -= OnUpdated;
        _pending?.Cancel();
        _pending?.Dispose();
    }
}
