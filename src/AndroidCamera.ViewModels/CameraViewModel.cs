using System.Globalization;
using AndroidCamera.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AndroidCamera.ViewModels;

/// <summary>The main screen: live preview, status, statistics, the virtual camera and the phone.</summary>
public sealed partial class CameraViewModel : ObservableObject
{
    private readonly CameraSession _session;
    private Preferences _settings;

    public CameraViewModel(CameraSession session)
    {
        _session = session;
        _settings = session.Current;
        ApplyStatus(session.Status.State, session.Status.Text, session.IsLive, false);
        ApplyPhone(null);
        ApplySettingsSummary();
        session.Updated += OnUpdated;
        session.DecoderFellBack += reason =>
        {
            NoticeTitle = "Decoder switched";
            NoticeText = "Hardware decoding failed, so the picture is now decoded by ffmpeg. " + reason;
            ShowNotice = true;
        };
        session.BlurFailed += reason =>
        {
            NoticeTitle = "Background blur turned off";
            NoticeText = "Background blur failed and was turned off so streaming can continue. " + reason;
            ShowNotice = true;
        };
        session.StabilizationFailed += reason =>
        {
            NoticeTitle = "Image stabilization turned off";
            NoticeText = "Streaming continues. " + reason;
            ShowNotice = true;
        };
    }

    /// <summary>A non-blocking message about a stream or picture change, closed by the user.</summary>
    [ObservableProperty] private bool _showNotice;
    [ObservableProperty] private string _noticeTitle = "Decoder switched";
    [ObservableProperty] private string _noticeText = "";

    [ObservableProperty] private StreamState _state = StreamState.Stopped;
    /// <summary>"Camera active", "Paused", "Error"… shown next to the title.</summary>
    [ObservableProperty] private string _stateLabel = "Stopped";
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _toggleLabel = "Start";
    [ObservableProperty] private bool _canToggle = true;

    /// <summary>The latest preview frame; null when there is none.</summary>
    [ObservableProperty] private Thumbnail? _preview;
    [ObservableProperty] private bool _hasPicture;
    /// <summary>What the empty preview says.</summary>
    [ObservableProperty] private string _placeholderText = "No video signal";

    [ObservableProperty] private string _statsText = "";
    [ObservableProperty] private string _modeBadge = "720p";
    [ObservableProperty] private string _rateText = "";

    [ObservableProperty] private bool _showError;
    [ObservableProperty] private bool _showWarning;
    [ObservableProperty] private string _messageTitle = "";
    [ObservableProperty] private string _message = "";

    [ObservableProperty] private ConsumerState _consumer = ConsumerState.NoCamera;
    [ObservableProperty] private string _consumerText = "Camera not open";
    [ObservableProperty] private bool _inUse;

    [ObservableProperty] private bool _showPhone = true;
    [ObservableProperty] private string _phoneSubtitle = "Phone";
    [ObservableProperty] private string _phoneModel = "Not connected";
    [ObservableProperty] private string _phoneDetails = "";
    [ObservableProperty] private bool _phoneWarning;

    [RelayCommand]
    private void Toggle() => _session.Toggle();

    private void OnUpdated(MonitorState s)
    {
        if (s.Settings is not null)
        {
            _settings = s.Settings;
            ApplySettingsSummary();
            ApplyPhone(s.Phone);
        }
        if (s.Picture is { } pic)
        {
            Preview = pic.Image;
            HasPicture = pic.Image is not null;
        }
        ApplyStatus(s.State, s.Status, s.Live, s.Busy);
        ApplyPhone(s.Phone);
        Consumer = s.Consumer;
        InUse = s.Consumer == ConsumerState.InUse;
        ConsumerText = s.Consumer switch
        {
            ConsumerState.InUse => "In use",
            ConsumerState.NotInUse => "Not in use",
            _ => "Camera not open",
        };
        StatsText = s.Stats is { } st ? FormatStats(st) : "";
    }

    private static string FormatStats(StreamStats s)
    {
        var inv = CultureInfo.InvariantCulture;
        var parts = new List<string> { string.Create(inv, $"{s.Fps:0.#} fps") };
        if (s.Kbps > 0) parts.Add(string.Create(inv, $"{s.Kbps / 1000:0.0} Mbps"));
        parts.Add(Clock(s.Uptime));
        return string.Join("  ·  ", parts);
    }

    /// <summary>m:ss, or h:mm:ss after an hour.</summary>
    public static string Clock(int seconds)
    {
        int h = seconds / 3600, m = seconds / 60 % 60, s = seconds % 60;
        return h > 0 ? $"{h}:{m:00}:{s:00}" : $"{m}:{s:00}";
    }

    private void ApplyStatus(StreamState state, string text, bool live, bool busy)
    {
        State = state;
        IsRunning = live;
        IsBusy = busy;
        CanToggle = !busy;
        ToggleLabel = live ? "Stop" : "Start";
        StateLabel = HasPicture ? "Camera active" : state switch
        {
            StreamState.Stopped => "Stopped",
            StreamState.Connecting => "Connecting",
            StreamState.Streaming => "Camera active",
            StreamState.Reconnecting => "Reconnecting",
            StreamState.Idle => "Paused",
            StreamState.Error => "Error",
            _ => state.ToString(),
        };
        PlaceholderText = state switch
        {
            StreamState.Idle => Messages.Idle,
            StreamState.Reconnecting => "Reconnecting…",
            StreamState.Connecting => Messages.Connecting,
            _ => "No video signal",
        };
        var showMessage = state is StreamState.Error or StreamState.Reconnecting;
        ShowError = showMessage && state == StreamState.Error;
        ShowWarning = showMessage && state == StreamState.Reconnecting;
        Message = showMessage ? text : "";
        MessageTitle = state == StreamState.Error ? "Camera stopped" : "Connection lost";
    }

    private void ApplySettingsSummary()
    {
        ModeBadge = _settings.Size == "1920x1080" ? "1080p" : "720p";
        RateText = $"{_settings.FPS} fps" + (_settings.Source == Sources.Android ? $" · {_settings.Rate} Mbps" : " · iPhone");
        ShowPhone = _settings.Source == Sources.Android;
    }

    private void ApplyPhone(PhoneInfo? phone)
    {
        if (phone is null)
        {
            PhoneSubtitle = "Phone";
            PhoneModel = "Not connected";
            PhoneDetails = "Connect it over USB with USB debugging enabled.";
            PhoneWarning = false;
            return;
        }
        var inv = CultureInfo.InvariantCulture;
        PhoneSubtitle = "Phone · Android " + phone.Android;
        PhoneModel = phone.Model;
        PhoneDetails = string.Create(inv, $"Battery {phone.Battery}%") + (phone.Charging ? " (charging)" : "") +
                       string.Create(inv, $" · {phone.TempC:0.0} °C") +
                       (phone.IsHot ? " · hot: lower the resolution or bitrate" : phone.IsLowBattery ? " · low battery" : "");
        PhoneWarning = phone.IsHot || phone.IsLowBattery;
    }
}
