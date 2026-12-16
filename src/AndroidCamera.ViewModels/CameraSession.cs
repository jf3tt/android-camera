using AndroidCamera.Core;
using AndroidCamera.Core.Video;

namespace AndroidCamera.ViewModels;

/// <summary>Runs an action on the UI thread.</summary>
public interface IUiDispatcher
{
    void Post(Action action);
}

/// <summary>
/// The application's single camera: the controller, the phone monitor and the
/// monitor feed, with updates delivered on the UI thread. View models talk only to this.
/// </summary>
public sealed partial class CameraSession : IAsyncDisposable
{
    private readonly CameraController _camera;
    private readonly PhoneMonitor _phone;
    private readonly MonitorService _monitor;
    private readonly IUiDispatcher _ui;
    private int _pictureInFlight;
    private readonly IDecoderNotices _notices;

    public CameraSession(CameraController camera, PhoneMonitor phone, MonitorService monitor, IUiDispatcher ui, IDecoderNotices notices)
    {
        _notices = notices;
        notices.FellBackToFFmpeg += OnFellBack;
        _camera = camera;
        _phone = phone;
        _monitor = monitor;
        _ui = ui;
        _monitor.PictureWanted = () => IsWindowVisible() && Volatile.Read(ref _pictureInFlight) == 0;
        _monitor.Updated += OnMonitorUpdated;
        _camera.CapabilitiesChanged += OnCapabilitiesChanged;
        _camera.BlurFailed += OnBlurFailed;
        _camera.StabilizationFailed += OnStabilizationFailed;
    }

    /// <summary>What the phone camera supports, once a stream has reported it.</summary>
    public CameraCapabilities? Capabilities => _camera.Capabilities;

    /// <summary>Raised on the UI thread when <see cref="Capabilities"/> changes.</summary>
    public event Action? CapabilitiesChanged;

    private void OnCapabilitiesChanged() => _ui.Post(() => CapabilitiesChanged?.Invoke());

    /// <summary>Whether the main window shows the preview; a hidden window gets no pictures at all.</summary>
    public Func<bool> IsWindowVisible { get; set; } = () => true;

    /// <summary>Raised on the UI thread with each new monitor state.</summary>
    public event Action<MonitorState>? Updated;

    public Preferences Current => _camera.Current;
    public CameraStatus Status => _camera.Status;
    public bool IsLive => _camera.Live;
    public PhoneInfo? Phone => _phone.Info;

    /// <summary>Told when a stream that had delivered frames is lost (any thread).</summary>
    public event Action<Exception>? StreamLost
    {
        add => _camera.StreamLost += value;
        remove => _camera.StreamLost -= value;
    }

    /// <summary>Told each time the phone becomes hot (any thread).</summary>
    public event Action<PhoneInfo>? PhoneBecameHot
    {
        add => _phone.BecameHot += value;
        remove => _phone.BecameHot -= value;
    }

    /// <summary>Raised on the UI thread when Auto mode switched from Media Foundation to ffmpeg; the text says why.</summary>
    public event Action<string>? DecoderFellBack;

    private void OnFellBack(string reason) => _ui.Post(() => DecoderFellBack?.Invoke(reason));

    /// <summary>Raised on the UI thread when background blur failed and was turned off; the text says why.</summary>
    public event Action<string>? BlurFailed;

    private void OnBlurFailed(string reason) => _ui.Post(() => BlurFailed?.Invoke(reason));

    /// <summary>Raised on the UI thread when image stabilization failed.</summary>
    public event Action<string>? StabilizationFailed;

    private void OnStabilizationFailed(string reason) => _ui.Post(() => StabilizationFailed?.Invoke(reason));

    public void Begin()
    {
        _phone.Start();
        if (Current.Source == Sources.Android) _phone.ListCameras();
        _monitor.Start();
        _camera.RequestStart();
    }

    public void Start() => _camera.RequestStart();
    public void Stop() => _camera.RequestStop();
    public void Toggle() { if (IsLive) Stop(); else Start(); }

    public async Task ApplyAsync(Preferences preferences)
    {
        await _camera.ApplyAsync(preferences).ConfigureAwait(false);
        _phone.Refresh(); // the source may have changed to Android
    }

    /// <summary>Applies a change computed from the current settings (see <see cref="CameraController.UpdateAsync"/>).</summary>
    public async Task UpdateAsync(Func<Preferences, Preferences> change)
    {
        await _camera.UpdateAsync(change).ConfigureAwait(false);
        _phone.Refresh();
    }

    public void RefreshCameras() => _phone.ListCameras();

    private void OnMonitorUpdated(MonitorState state, bool sentPicture)
    {
        if (sentPicture) Interlocked.Exchange(ref _pictureInFlight, 1);
        _ui.Post(() =>
        {
            try { Updated?.Invoke(state); }
            finally { if (sentPicture) Interlocked.Exchange(ref _pictureInFlight, 0); }
        });
    }

    public async ValueTask DisposeAsync()
    {
        _notices.FellBackToFFmpeg -= OnFellBack;
        _camera.BlurFailed -= OnBlurFailed;
        _camera.StabilizationFailed -= OnStabilizationFailed;
        _camera.CapabilitiesChanged -= OnCapabilitiesChanged;
        _monitor.Updated -= OnMonitorUpdated;
        await _monitor.DisposeAsync().ConfigureAwait(false); // stops pushing before the UI goes away
        await _phone.DisposeAsync().ConfigureAwait(false);
        await _camera.DisposeAsync().ConfigureAwait(false);
    }
}
