using System.Globalization;
using AndroidCamera.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AndroidCamera.ViewModels;

/// <summary>
/// The picture panel next to the preview: zoom, mirror, brightness, contrast and saturation.
/// Changes apply to the picture right away (the Media Foundation decoder follows them without
/// restarting the stream) and are saved like every other setting. Only these fields are
/// written, merged into the settings as they are when applied.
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
    }

    // ---- Framing ----

    public double Zoom { get => _model.Zoom; set => Change(nameof(Zoom), p => p with { Zoom = Clamp(value, ZoomMin, ZoomMax) }, nameof(ZoomText)); }
    public string ZoomText => (_model.Zoom / 100.0).ToString("0.00", CultureInfo.InvariantCulture) + "×";
    public bool Mirror { get => _model.Mirror; set => Change(nameof(Mirror), p => p with { Mirror = value }); }

    // ---- Color ----

    public double Light { get => _model.Light; set => Change(nameof(Light), p => p with { Light = Clamp(value, LightMin, LightMax) }, nameof(LightText)); }
    public string LightText => Signed(_model.Light);
    public double Contrast { get => _model.Contrast; set => Change(nameof(Contrast), p => p with { Contrast = Clamp(value, ContrastMin, ContrastMax) }, nameof(ContrastText)); }
    public string ContrastText => _model.Contrast + "%";
    public double Color { get => _model.Color; set => Change(nameof(Color), p => p with { Color = Clamp(value, ColorMin, ColorMax) }, nameof(ColorText)); }
    public string ColorText => _model.Color + "%";

    /// <summary>Whether any adjustment differs from its default (enables "Reset").</summary>
    public bool IsAdjusted => _model.WithPicture(Preferences.Defaults) != _model;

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
            await _session.UpdateAsync(current => current.WithPicture(picture));
            Error = "";
        }
        catch (Exception e) when (e is CameraException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Error = e.Message;
        }
    }

    /// <summary>Returns the picture adjustments to their defaults and applies them; other settings are not touched.</summary>
    [RelayCommand(CanExecute = nameof(IsAdjusted))]
    private async Task ResetAsync()
    {
        _pending?.Cancel();
        LoadFrom(_model.WithPicture(Preferences.Defaults));
        await ApplyNowAsync();
    }

    private void OnUpdated(MonitorState s)
    {
        if (_disposed || s.Settings is not { } settings) return;
        // A pushed state (after an apply, or a change made in the tray) must not overwrite an edit that is not applied yet.
        if (!_dirty && settings.WithPicture(_model) != settings) LoadFrom(settings);
    }

    private void LoadFrom(Preferences p)
    {
        _syncing = true;
        try
        {
            _model = p;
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
        _pending?.Cancel();
        _pending?.Dispose();
    }
}
