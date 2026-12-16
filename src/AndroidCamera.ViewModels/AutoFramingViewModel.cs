using System.Globalization;
using AndroidCamera.Core;
using AndroidCamera.Core.Video;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AndroidCamera.ViewModels;

/// <summary>
/// The Auto framing section of the panel: on or off, how closely to frame, how fast to follow, and the largest zoom it may
/// add. Auto framing crops the picture after the Picture section's digital zoom, so the two multiply. Changes apply to the
/// running stream at once (no restart) and are saved; only these fields are written.
/// </summary>
public sealed partial class AutoFramingViewModel : ObservableObject, IDisposable
{
    public const int TightnessMin = 0, TightnessMax = 100;
    public const int SpeedMin = 0, SpeedMax = 100;
    public const int MaxZoomMin = Preferences.MinFramingMaxZoom, MaxZoomMax = Preferences.MaxFramingMaxZoom;

    private readonly CameraSession _session;
    private readonly TimeSpan _delay;
    private Preferences _model;
    private CancellationTokenSource? _pending;
    private AutoFramingStatus _status = AutoFramingStatus.Off;
    private string _shownStatus = "";
    private bool _dirty, _disposed, _syncing;

    public AutoFramingViewModel(CameraSession session, TimeSpan? applyDelay = null)
    {
        _session = session;
        _delay = applyDelay ?? PictureViewModel.ApplyDelay;
        _model = session.Current;
        session.Updated += OnUpdated;
        session.AutoFramingFailed += OnFailed;
    }

    public bool IsOn
    {
        get => _model.AutoFraming;
        set
        {
            if (value) ShowFailure = false;
            Change(nameof(IsOn), p => p with { AutoFraming = value }, nameof(StatusText), nameof(HasStatus));
        }
    }

    public double Tightness
    {
        get => _model.FramingTightness;
        set => Change(nameof(Tightness), p => p with { FramingTightness = Clamp(value, TightnessMin, TightnessMax) }, nameof(TightnessText));
    }

    public string TightnessText => _model.FramingTightness switch { < 34 => "Wide", < 67 => "Medium", _ => "Close" };

    public double Speed
    {
        get => _model.FramingSpeed;
        set => Change(nameof(Speed), p => p with { FramingSpeed = Clamp(value, SpeedMin, SpeedMax) }, nameof(SpeedText));
    }

    public string SpeedText => _model.FramingSpeed switch { < 34 => "Smooth", < 67 => "Balanced", _ => "Quick" };

    public double MaxZoom
    {
        get => _model.FramingMaxZoom;
        set => Change(nameof(MaxZoom), p => p with { FramingMaxZoom = Clamp(Math.Round(value / 10) * 10, MaxZoomMin, MaxZoomMax) },
            nameof(MaxZoomText), nameof(ZoomNote));
    }

    public string MaxZoomText => Times(_model.FramingMaxZoom / 100.0);

    /// <summary>How auto framing combines with the manual digital zoom (Picture section).</summary>
    public string ZoomNote
    {
        get
        {
            double manual = _model.Zoom / 100.0, framing = _model.FramingMaxZoom / 100.0;
            return _model.Zoom == 100
                ? $"Works on top of Digital zoom in Picture. Up to {Times(framing)} in total."
                : $"Works on top of Digital zoom in Picture ({Times(manual)}): up to {Times(manual * framing)} in total.";
        }
    }

    /// <summary>What auto framing is doing right now, while it is on.</summary>
    public string StatusText
    {
        get
        {
            if (!_model.AutoFraming) return "";
            var s = _status;
            if (!s.Active) return _session.IsLive ? "Starting…" : "Starts with the camera.";
            if (s.Faces == 0) return s.Zoom > 1.005 ? "Nobody in view: returning to the whole picture." : "Nobody in view: showing the whole picture.";
            var people = s.Faces == 1 ? "1 person" : s.Faces.ToString(CultureInfo.InvariantCulture) + " people";
            return $"Framing {people} at {Times(s.Zoom)}.";
        }
    }

    public bool HasStatus => StatusText.Length > 0;

    /// <summary>Auto framing failed and turned itself off; the stream went on (closable notice).</summary>
    [ObservableProperty] private bool _showFailure;
    [ObservableProperty] private string _failureText = "";

    [ObservableProperty] private string _error = "";
    public bool HasError => Error.Length > 0;
    partial void OnErrorChanged(string value) => OnPropertyChanged(nameof(HasError));

    private void OnFailed(string reason)
    {
        if (_disposed) return;
        FailureText = "Auto framing stopped working and was turned off; the camera keeps streaming. You can turn it on again. " + reason;
        ShowFailure = true;
    }

    private static int Clamp(double v, int min, int max) => Math.Clamp((int)Math.Round(v), min, max);
    private static string Times(double zoom) => zoom.ToString("0.00", CultureInfo.InvariantCulture) + "×";

    private void Change(string name, Func<Preferences, Preferences> update, params string[] alsoChanged)
    {
        if (_syncing) return;
        var next = update(_model);
        if (next == _model) return;
        _model = next;
        OnPropertyChanged(name);
        foreach (var n in alsoChanged) OnPropertyChanged(n);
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

    /// <summary>Applies the current choices now.</summary>
    public async Task ApplyNowAsync()
    {
        var framing = _model;
        _dirty = false;
        try
        {
            await _session.UpdateAsync(current => current.WithAutoFraming(framing));
            Error = "";
        }
        catch (Exception e) when (e is CameraException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Error = e.Message;
        }
    }

    private void OnUpdated(MonitorState s)
    {
        if (_disposed) return;
        if (s.Settings is { } settings)
        {
            // A pushed state must not overwrite an edit that is not applied yet; the rest (such as the manual zoom) is taken.
            var next = _dirty ? settings.WithAutoFraming(_model) : settings;
            if (next != _model)
            {
                _model = next;
                _syncing = true;
                try { OnPropertyChanged(string.Empty); }
                finally { _syncing = false; }
            }
        }
        _status = _session.AutoFramingStatus;
        var text = StatusText;
        if (text != _shownStatus)
        {
            _shownStatus = text;
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(HasStatus));
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _session.Updated -= OnUpdated;
        _session.AutoFramingFailed -= OnFailed;
        _pending?.Cancel();
        _pending?.Dispose();
    }
}
