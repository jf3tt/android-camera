using System.Collections.ObjectModel;
using System.Globalization;
using AndroidCamera.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AndroidCamera.ViewModels;

/// <summary>One entry of a list on the panel: a settings value and its label.</summary>
public sealed record ChoiceOption(string Key, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// The picture panel next to the preview: zoom, mirror, brightness, contrast, saturation, and the phone camera's white
/// balance and focus. Changes apply right away (the Media Foundation decoder follows the picture adjustments and the
/// scrcpy server the camera controls without restarting the stream) and are saved like every other setting. Only these
/// fields are written, merged into the settings as they are when applied. The camera lists show what the phone camera
/// supports once a stream has reported it (<see cref="CameraCapabilities"/>).
/// </summary>
public sealed partial class PictureViewModel : ObservableObject, IDisposable
{
    /// <summary>Short enough to feel immediate while a slider is dragged, long enough not to save every step.</summary>
    public static readonly TimeSpan ApplyDelay = TimeSpan.FromMilliseconds(60);

    public const int ZoomMin = 100, ZoomMax = 300;
    public const int LightMin = -50, LightMax = 50;
    public const int ContrastMin = 50, ContrastMax = 150;
    public const int ColorMin = 0, ColorMax = 200;

    private readonly CameraSession _session;
    private readonly TimeSpan _delay;
    private Preferences _model;
    private CancellationTokenSource? _pending;
    private bool _syncing;
    private bool _dirty;
    private bool _disposed;

    public PictureViewModel(CameraSession session, TimeSpan? applyDelay = null)
    {
        _session = session;
        _delay = applyDelay ?? ApplyDelay;
        _model = session.Current;
        session.Updated += OnUpdated;
        session.CapabilitiesChanged += OnCapabilitiesChanged;
        session.StabilizationFailed += OnStabilizationFailed;
        RebuildCameraOptions();
    }

    // ---- Framing ----

    public double Zoom { get => _model.Zoom; set => Change(nameof(Zoom), p => p with { Zoom = Clamp(value, ZoomMin, ZoomMax) }, nameof(ZoomText)); }
    public string ZoomText => (_model.Zoom / 100.0).ToString("0.00", CultureInfo.InvariantCulture) + "×";
    public bool Mirror { get => _model.Mirror; set => Change(nameof(Mirror), p => p with { Mirror = value }); }
    public bool ImageStabilization
    {
        get => _model.ImageStabilization;
        set => Change(nameof(ImageStabilization), p => p with { ImageStabilization = value });
    }

    public bool BackgroundBlur { get => _model.BackgroundBlur; set => Change(nameof(BackgroundBlur), p => p with { BackgroundBlur = value }); }
    public double BlurStrength { get => _model.BlurStrength; set => Change(nameof(BlurStrength), p => p with { BlurStrength = Clamp(value, 1, 100) }); }

    // ---- Color ----

    public double Light { get => _model.Light; set => Change(nameof(Light), p => p with { Light = Clamp(value, LightMin, LightMax) }, nameof(LightText)); }
    public string LightText => Signed(_model.Light);
    public double Contrast { get => _model.Contrast; set => Change(nameof(Contrast), p => p with { Contrast = Clamp(value, ContrastMin, ContrastMax) }, nameof(ContrastText)); }
    public string ContrastText => _model.Contrast + "%";
    public double Color { get => _model.Color; set => Change(nameof(Color), p => p with { Color = Clamp(value, ColorMin, ColorMax) }, nameof(ColorText)); }
    public string ColorText => _model.Color + "%";

    // ---- Phone camera (Android only) ----

    private static readonly Dictionary<string, string> WhiteBalanceLabels = new()
    {
        [WhiteBalanceChoice.Auto] = "Automatic",
        [WhiteBalanceChoice.Lock] = "Automatic, then locked",
        [WhiteBalanceChoice.Daylight] = "Daylight",
        [WhiteBalanceChoice.Cloudy] = "Cloudy",
        [WhiteBalanceChoice.Shade] = "Shade",
        [WhiteBalanceChoice.Twilight] = "Twilight",
        [WhiteBalanceChoice.Incandescent] = "Incandescent (bulbs)",
        [WhiteBalanceChoice.Fluorescent] = "Fluorescent",
        [WhiteBalanceChoice.WarmFluorescent] = "Warm fluorescent",
        [WhiteBalanceChoice.Manual] = "Manual temperature",
    };

    private static readonly Dictionary<string, string> FocusLabels = new()
    {
        [FocusChoice.Continuous] = "Continuous autofocus",
        [FocusChoice.Lock] = "Autofocus, then locked",
        [FocusChoice.Manual] = "Manual",
    };

    /// <summary>These controls belong to the Android phone camera.</summary>
    public bool IsAndroid => _model.Source == Sources.Android;

    /// <summary>The server has reported what this camera supports; until then the lists hold what nearly every camera has.</summary>
    public bool CapabilitiesKnown => _session.Capabilities is not null;
    private CameraCapabilities Caps => _session.Capabilities ?? CameraCapabilities.Unknown;

    public ObservableCollection<ChoiceOption> WhiteBalanceOptions { get; } = [];
    public ObservableCollection<ChoiceOption> FocusOptions { get; } = [];

    public bool CanLockExposure => Caps.SupportsExposureLock;

    public int ExposureIndex
    {
        get => _model.ExposureLocked ? 1 : 0;
        set
        {
            if (!CanLockExposure || value is < 0 or > 1) return;
            Change(nameof(ExposureIndex), p => p with { ExposureLocked = value == 1 });
        }
    }

    public string ExposureHelp => CapabilitiesKnown && !CanLockExposure
        ? "Exposure lock is unavailable for this stream."
        : "Lock holds the current exposure so the camera stops adjusting to changes in light.";

    public int WhiteBalanceIndex
    {
        get => IndexOf(WhiteBalanceOptions, _model.WhiteBalance);
        set
        {
            if (value < 0 || value >= WhiteBalanceOptions.Count) return;
            var key = WhiteBalanceOptions[value].Key;
            Change(nameof(WhiteBalanceIndex), p => p with { WhiteBalance = key }, nameof(IsManualWhiteBalance), nameof(WhiteBalanceHelp));
        }
    }

    public bool IsManualWhiteBalance => _model.WhiteBalance == WhiteBalanceChoice.Manual;
    public double KelvinMin => Caps.MinKelvin;
    public double KelvinMax => Caps.MaxKelvin;
    public double Kelvin
    {
        get => _model.WhiteBalanceKelvin;
        set => Change(nameof(Kelvin), p => p with { WhiteBalanceKelvin = Clamp(Math.Round(value / 50) * 50, Caps.MinKelvin, Caps.MaxKelvin) }, nameof(KelvinText));
    }
    public string KelvinText => _model.WhiteBalanceKelvin.ToString(CultureInfo.InvariantCulture) + " K";

    public string WhiteBalanceHelp => _model.WhiteBalance switch
    {
        WhiteBalanceChoice.Auto => "The phone follows the light all the time. In mixed light the picture can drift between blue and yellow.",
        WhiteBalanceChoice.Lock => "The phone adapts to the light for a moment, then keeps the colours. To adapt again, choose Automatic and then this again.",
        WhiteBalanceChoice.Manual => "Set the colour of your light: about 2700 K for warm bulbs, 4000 K for white LEDs, 5500 K for daylight. "
            + "If the picture looks too yellow, lower it; too blue, raise it.",
        _ => "Fixed colours for this kind of light; the phone does not adapt.",
    };

    /// <summary>Whether the camera can focus at all (a fixed-focus camera has no focus modes).</summary>
    public bool HasFocus => Caps.Focus.Count > 0;
    public bool IsFixedFocus => !HasFocus;

    public int FocusIndex
    {
        get => IndexOf(FocusOptions, _model.Focus);
        set
        {
            if (value < 0 || value >= FocusOptions.Count) return;
            var key = FocusOptions[value].Key;
            Change(nameof(FocusIndex), p => p with { Focus = key }, nameof(IsManualFocus), nameof(FocusHelp));
        }
    }

    public bool IsManualFocus => _model.Focus == FocusChoice.Manual;
    public double FocusPosition
    {
        get => _model.FocusPosition;
        set => Change(nameof(FocusPosition), p => p with { FocusPosition = Clamp(value, 0, 100) }, nameof(FocusText));
    }

    /// <summary>The distance the manual focus position stands for (approximate: phones calibrate it only roughly).</summary>
    public string FocusText
    {
        get
        {
            if (Caps.FocusDiopters <= 0) return _model.FocusPosition + "%";
            var metres = Caps.FocusMetres(_model.FocusPosition);
            if (double.IsInfinity(metres)) return "Infinity";
            return metres >= 1
                ? "≈ " + metres.ToString(metres >= 10 ? "0" : "0.0", CultureInfo.InvariantCulture) + " m"
                : "≈ " + Math.Round(metres * 100).ToString(CultureInfo.InvariantCulture) + " cm";
        }
    }

    public string FocusHelp => _model.Focus switch
    {
        FocusChoice.Lock => "Focuses once, then keeps that distance so the lens stops hunting. To focus again, choose Continuous and then this again.",
        FocusChoice.Manual => "A fixed distance; the phone never refocuses.",
        _ => "The phone keeps focusing; the lens may hunt when something moves.",
    };

    private static int IndexOf(IList<ChoiceOption> options, string key)
    {
        for (var i = 0; i < options.Count; i++)
            if (options[i].Key == key) return i;
        return -1;
    }

    /// <summary>Fills the lists with what the camera supports, plus the current choice so it stays visible.</summary>
    private void RebuildCameraOptions()
    {
        var caps = Caps;
        _syncing = true;
        try
        {
            Fill(WhiteBalanceOptions, WhiteBalanceChoice.All.Where(k => caps.Supports(k) || k == _model.WhiteBalance), WhiteBalanceLabels);
            Fill(FocusOptions, FocusChoice.All.Where(k => caps.Focus.Contains(k) || (caps.Focus.Count > 0 && k == _model.Focus)), FocusLabels);
        }
        finally
        {
            _syncing = false;
        }
        foreach (var name in new[]
                 {
                     nameof(CapabilitiesKnown), nameof(WhiteBalanceIndex), nameof(KelvinMin), nameof(KelvinMax), nameof(HasFocus),
                     nameof(IsFixedFocus), nameof(FocusIndex), nameof(FocusText), nameof(CanLockExposure), nameof(ExposureHelp),
                 })
            OnPropertyChanged(name);
    }

    private static void Fill(ObservableCollection<ChoiceOption> list, IEnumerable<string> keys, Dictionary<string, string> labels)
    {
        var wanted = keys.Select(k => new ChoiceOption(k, labels[k])).ToList();
        if (wanted.SequenceEqual(list)) return;
        list.Clear();
        foreach (var o in wanted) list.Add(o);
    }

    private void OnCapabilitiesChanged()
    {
        if (!_disposed) RebuildCameraOptions();
    }

    private void OnStabilizationFailed(string reason)
    {
        if (!_disposed && _model.ImageStabilization)
            LoadFrom(_model with { ImageStabilization = false });
    }

    /// <summary>Whether any adjustment differs from its default (enables "Reset").</summary>
    public bool IsAdjusted => _model.WithPanel(Preferences.Defaults) != _model;

    // ---- Status ----

    [ObservableProperty] private string _error = "";
    public bool HasError => Error.Length > 0;
    partial void OnErrorChanged(string value) => OnPropertyChanged(nameof(HasError));

    private static int Clamp(double v, int min, int max) => Math.Clamp((int)Math.Round(v), min, max);
    private static string Signed(int v) => v > 0 ? "+" + v.ToString(CultureInfo.InvariantCulture) : v.ToString(CultureInfo.InvariantCulture);

    // ---- Applying ----

    private void Change(string name, Func<Preferences, Preferences> update, params string[] alsoChanged)
    {
        if (_syncing) return;
        var next = update(_model);
        if (next == _model) return;
        _model = next;
        OnPropertyChanged(name);
        foreach (var n in alsoChanged) OnPropertyChanged(n);
        OnPropertyChanged(nameof(IsAdjusted));
        ResetCommand.NotifyCanExecuteChanged();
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

    /// <summary>Applies the current adjustments now.</summary>
    public async Task ApplyNowAsync()
    {
        var picture = _model;
        _dirty = false;
        try
        {
            await _session.UpdateAsync(current => current.WithPanel(picture));
            Error = "";
        }
        catch (Exception e) when (e is CameraException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Error = e.Message;
        }
    }

    /// <summary>Returns everything on the panel to its default and applies it; other settings are not touched.</summary>
    [RelayCommand(CanExecute = nameof(IsAdjusted))]
    private async Task ResetAsync()
    {
        _pending?.Cancel();
        LoadFrom(_model.WithPanel(Preferences.Defaults));
        await ApplyNowAsync();
    }

    private void OnUpdated(MonitorState s)
    {
        if (_disposed || s.Settings is not { } settings) return;
        // A pushed state (after an apply, or a change made in the tray) must not overwrite an edit that is not applied yet.
        if (!_dirty)
        {
            if (settings != _model) LoadFrom(settings);
        }
        else if (settings.WithPanel(_model) != _model)
        {
            _model = settings.WithPanel(_model); // the rest (such as the source) changed elsewhere
            OnPropertyChanged(nameof(IsAndroid));
        }
    }

    private void LoadFrom(Preferences p)
    {
        _syncing = true;
        try
        {
            var rebuild = p.WhiteBalance != _model.WhiteBalance || p.Focus != _model.Focus;
            _model = p;
            if (rebuild) RebuildCameraOptions(); // keeps the current choice in the lists
            _syncing = true;
            OnPropertyChanged(string.Empty); // every property
            ResetCommand.NotifyCanExecuteChanged();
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
        _session.CapabilitiesChanged -= OnCapabilitiesChanged;
        _session.StabilizationFailed -= OnStabilizationFailed;
        _pending?.Cancel();
        _pending?.Dispose();
    }
}
