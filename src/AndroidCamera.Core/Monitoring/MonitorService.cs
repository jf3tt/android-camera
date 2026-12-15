using Microsoft.Extensions.Logging;

namespace AndroidCamera.Core;

/// <summary>
/// Publishes <see cref="MonitorState"/> on every new preview frame and at least
/// every <see cref="Interval"/>. A new picture is built only when the consumer
/// asked for one (<see cref="PictureWanted"/>), so a slow or hidden window lowers
/// the preview rate instead of building a backlog.
/// </summary>
public sealed class MonitorService : IAsyncDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(140);

    private readonly CameraController _camera;
    private readonly PhoneMonitor _phone;
    private readonly ILogger _log;
    private readonly CameraMonitor _monitor = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _frames = new(0, 1);
    private Task? _loop;

    /// <summary>Whether the UI can take a new picture right now (visible and the previous one handled).</summary>
    public Func<bool> PictureWanted { get; set; } = () => true;

    /// <summary>Raised on a background thread; the subscriber marshals to the UI thread.</summary>
    public event Action<MonitorState, bool>? Updated;

    public MonitorService(CameraController camera, PhoneMonitor phone, ILogger<MonitorService> log)
    {
        _camera = camera;
        _phone = phone;
        _log = log;
        camera.FrameAvailable += OnFrame;
    }

    private void OnFrame()
    {
        try { _frames.Release(); } catch (SemaphoreFullException) { }
    }

    public void Start() => _loop ??= Task.Run(LoopAsync);

    private async Task LoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            bool periodic;
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var delay = Task.Delay(Interval, wait.Token);
                var frame = _frames.WaitAsync(wait.Token);
                var done = await Task.WhenAny(delay, frame).ConfigureAwait(false);
                periodic = done == delay;
                await wait.CancelAsync().ConfigureAwait(false);
                try { await Task.WhenAll(delay, frame).ConfigureAwait(false); } catch (OperationCanceledException) { }
                if (ct.IsCancellationRequested) return;
            }

            var canPicture = PictureWanted();
            if (!canPicture && !periodic) continue; // the periodic push still runs
            try
            {
                var (state, sent) = _monitor.Next(DateTimeOffset.UtcNow, _camera, _phone.Info, _phone.Cameras, canPicture);
                Updated?.Invoke(state, sent);
            }
            catch (Exception e)
            {
                _log.LogError(e, "Monitor update failed");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _camera.FrameAvailable -= OnFrame;
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        _cts.Dispose();
    }
}
