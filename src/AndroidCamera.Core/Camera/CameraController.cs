using System.Threading.Channels;
using AndroidCamera.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace AndroidCamera.Core;

public enum StreamState { Stopped, Connecting, Streaming, Reconnecting, Idle, Error }

public sealed record CameraStatus(StreamState State, string Text);

/// <summary>Whether an application currently reads the virtual camera.</summary>
public enum ConsumerState { NoCamera = -1, NotInUse = 0, InUse = 1 }

/// <summary>Lifecycle delays; tests shorten them.</summary>
public sealed record CameraTiming
{
    /// <summary>First reconnect delay, doubled per attempt.</summary>
    public TimeSpan BackoffBase { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan BackoffMax { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>A stream that ran this long restarts the backoff.</summary>
    public TimeSpan WorkedAfter { get; init; } = TimeSpan.FromSeconds(20);
    /// <summary>Unused time before PauseIdle stops the phone.</summary>
    public TimeSpan IdleGrace { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan ConsumerPoll { get; init; } = TimeSpan.FromMilliseconds(500);
    /// <summary>A little under one frame at 30 fps, so jitter does not halve the rate.</summary>
    public TimeSpan PreviewEvery { get; init; } = TimeSpan.FromMilliseconds(25);

    public static CameraTiming Default { get; } = new();
}

/// <summary>
/// Owns the streaming lifecycle. Lifecycle changes (start, stop, restart) run one
/// at a time on a worker, so callers never wait for the phone. Everything read
/// by other threads is a volatile or interlocked field.
/// </summary>
public sealed partial class CameraController : IAsyncDisposable
{
    private readonly IFrameSource _source;
    private readonly IFrameSinkFactory _sinks;
    private readonly IPreferencesPersistence _persistence;
    private readonly CameraTiming _timing;
    private readonly ILogger _log;

    private readonly object _settingsGate = new();
    private Preferences _settings;
    private readonly SemaphoreSlim _applyGate = new(1, 1);
    private FrameOutput? _output; // the output of the source run in progress, if any

    private readonly Channel<Func<Task>> _ops = Channel.CreateUnbounded<Func<Task>>(new() { SingleReader = true });
    private readonly Task _worker;
    private int _pending;

    // Owned by the worker.
    private CancellationTokenSource? _cts;
    private Task? _streamTask;
    // A restart hands the virtual camera from the stopped run to the next one, so applications keep reading it
    // (they get the last picture meanwhile) instead of being left on a camera that was removed.
    private bool _keepSink;
    private SinkSession? _keptSink;
    private CameraCapabilities? _capabilities;

    private int _live;
    private CameraStatus _status = new(StreamState.Stopped, Messages.Stopped);
    private Thumbnail? _preview;
    private long _settingsSeq;
    private long _since; // unix nanoseconds of the current connection's first frame, 0 if none
    private long _framesIn;
    private long _bytesIn;
    private int _consumer = (int)ConsumerState.NoCamera;

    /// <summary>Told when a stream that had delivered frames is lost.</summary>
    public event Action<Exception>? StreamLost;

    /// <summary>Raised, without blocking the stream, whenever the preview changes.</summary>
    public event Action? FrameAvailable;

    /// <summary>Raised (any thread) when <see cref="Capabilities"/> changes.</summary>
    public event Action? CapabilitiesChanged;

    /// <summary>Raised (any thread) when background blur fails and is turned off; the text says why.</summary>
    public event Action<string>? BlurFailed;

    /// <summary>What the selected phone camera supports, once a stream has reported it; null until then.</summary>
    public CameraCapabilities? Capabilities => Volatile.Read(ref _capabilities);

    public CameraController(IFrameSource source, IFrameSinkFactory sinks, IPreferencesPersistence persistence,
        CameraTiming timing, Preferences initial, ILogger<CameraController> log, Func<Video.IPersonSegmenter>? createSegmenter = null)
    {
        _source = source;
        _sinks = sinks;
        _persistence = persistence;
        _timing = timing;
        _settings = initial;
        CreateSegmenter = createSegmenter;
        _log = log;
        _worker = Task.Run(WorkerAsync);
    }

    public CameraStatus Status => Volatile.Read(ref _status);
    public Preferences Current { get { lock (_settingsGate) return _settings; } }
    /// <summary>Lifecycle operations are queued or running.</summary>
    public bool Busy => Volatile.Read(ref _pending) > 0;
    /// <summary>A stream task runs (including reconnects and pauses).</summary>
    public bool Live => Volatile.Read(ref _live) != 0;
    public Thumbnail? Preview => Volatile.Read(ref _preview);
    /// <summary>Bumped on every accepted settings change.</summary>
    public long SettingsSequence => Interlocked.Read(ref _settingsSeq);
    public long SinceUnixNanos => Interlocked.Read(ref _since);
    public long FramesIn => Interlocked.Read(ref _framesIn);
    public long BytesIn => Interlocked.Read(ref _bytesIn);
    public ConsumerState Consumer => (ConsumerState)Volatile.Read(ref _consumer);
    internal CameraTiming Timing => _timing;
    internal Func<Video.IPersonSegmenter>? CreateSegmenter { get; }
    internal ILogger Log => _log;

    public void RequestStart() => Enqueue(StartAsync);
    public void RequestStop() => Enqueue(StopAsync);

    /// <summary>Stops streaming and waits for the worker. Nothing may be requested afterwards.</summary>
    public async ValueTask DisposeAsync()
    {
        Enqueue(StopAsync);
        _ops.Writer.TryComplete();
        await _worker.ConfigureAwait(false);
    }

    private async Task WorkerAsync()
    {
        await foreach (var op in _ops.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try { await op().ConfigureAwait(false); }
            catch (Exception e) { _log.LogError(e, "Camera operation failed"); }
            finally { Interlocked.Decrement(ref _pending); }
        }
    }

    private void Enqueue(Func<Task> op)
    {
        Interlocked.Increment(ref _pending);
        if (!_ops.Writer.TryWrite(op)) Interlocked.Decrement(ref _pending);
    }

    /// <summary>
    /// Validates and persists new settings, then restarts a running stream if a
    /// setting that affects it changed. Picture adjustments reach a decoder that
    /// follows them live (<see cref="FrameOutput.LivePicture"/>), and white balance and focus
    /// a source that changes them live (<see cref="FrameOutput.LiveCameraControls"/>), without a restart.
    /// </summary>
    public Task ApplyAsync(Preferences next) => UpdateAsync(_ => next);

    /// <summary>
    /// Like <see cref="ApplyAsync"/>, but computes the new settings from the current ones while no other change
    /// is applied, so two editors changing different settings at the same time do not undo each other.
    /// </summary>
    public async Task<Preferences> UpdateAsync(Func<Preferences, Preferences> change)
    {
        await _applyGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var old = Current;
            var next = change(old);
            if (!next.IsValid()) throw CameraException.Of(CameraError.InvalidPrefs);
            await Task.Run(() => _persistence.Persist(old, next)).ConfigureAwait(false);
            lock (_settingsGate) _settings = next;
            Interlocked.Increment(ref _settingsSeq);
            if (next.Source != old.Source || next.Lens != old.Lens || next.CameraID != old.CameraID) SetCapabilities(null);
            if (next.StreamPart != old.StreamPart)
            {
                var output = Volatile.Read(ref _output);
                if (NeedsRestart(old, next, output)) Enqueue(RestartAsync);
                else if (CameraControlsChanged(old, next) && output?.CameraControls is { } send)
                {
                    try
                    {
                        await send(next).ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
                    {
                        // The stream is ending anyway; restart so the next run starts with these settings.
                        _log.LogWarning(e, "Could not change the camera white balance or focus live; restarting the stream");
                        Enqueue(RestartAsync);
                    }
                }
            }
            return next;
        }
        finally
        {
            _applyGate.Release();
        }
    }

    /// <summary>
    /// A change of picture adjustments, white balance or focus needs no restart when the running source follows it
    /// live, or when no source runs right now (the next run starts with the current settings).
    /// </summary>
    private static bool NeedsRestart(Preferences old, Preferences next, FrameOutput? output)
    {
        if (!next.SameStreamExceptPanel(old)) return true;
        if (output is null) return false;
        return (old.WithPicture(next) != old && !output.LivePicture) || (CameraControlsChanged(old, next) && !output.LiveCameraControls);
    }

    private static bool CameraControlsChanged(Preferences old, Preferences next) => old.WithCameraControls(next) != old;

    /// <summary>Restarts a running stream with the current settings, keeping the virtual camera when it still fits. Worker only.</summary>
    private async Task RestartAsync()
    {
        if (!IsRunning) return;
        _keepSink = true;
        try { await StopAsync().ConfigureAwait(false); }
        finally { _keepSink = false; }
        await StartAsync().ConfigureAwait(false);
    }

    internal void SetCapabilities(CameraCapabilities? capabilities)
    {
        if (Interlocked.Exchange(ref _capabilities, capabilities) == capabilities) return;
        CapabilitiesChanged?.Invoke();
    }

    private bool IsRunning => _streamTask is { IsCompleted: false };

    private void SetStatus(StreamState state, string text) => Volatile.Write(ref _status, new CameraStatus(state, text));

    private void ClearPreview() => Volatile.Write(ref _preview, null);

    /// <summary>Launches the stream with the current settings. Worker only.</summary>
    private async Task StartAsync()
    {
        if (IsRunning) return;
        var p = Current;
        var sink = Interlocked.Exchange(ref _keptSink, null);
        if (sink is not null && !sink.Fits(p))
        {
            // A new size or kind of camera: applications have to open the new one.
            await sink.DisposeAsync().ConfigureAwait(false);
            sink = null;
        }
        SetStatus(StreamState.Connecting, Messages.Connecting);
        ClearPreview();
        var cts = new CancellationTokenSource();
        _cts = cts;
        Volatile.Write(ref _live, 1);
        _streamTask = Task.Run(async () =>
        {
            try { await RunAsync(p, sink, cts.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _log.LogError(e, "Stream task crashed");
                SetStatus(StreamState.Error, Messages.ErrorPrefix + e.Message);
            }
            finally { Volatile.Write(ref _live, 0); }
        });
    }

    /// <summary>
    /// Ends a running stream. The status of a stream that already failed is kept,
    /// so the user can still read the error. Worker only.
    /// </summary>
    private async Task StopAsync()
    {
        if (_streamTask is null || _cts is null) return;
        var wasRunning = IsRunning;
        await _cts.CancelAsync().ConfigureAwait(false);
        try { await _streamTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
        _cts.Dispose();
        (_cts, _streamTask) = (null, null);
        if (!_keepSink && Interlocked.Exchange(ref _keptSink, null) is { } kept) await kept.DisposeAsync().ConfigureAwait(false);
        if (wasRunning)
        {
            SetStatus(StreamState.Stopped, Messages.Stopped);
            ClearPreview();
        }
    }

    /// <summary>
    /// Streams until stopped, reconnecting after failures. The virtual camera
    /// outlives reconnects and pauses, so applications keep the device and only
    /// see the picture freeze.
    /// </summary>
    private async Task RunAsync(Preferences p, SinkSession? session, CancellationToken ct)
    {
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                Exception? error = null;
                try
                {
                    session ??= OpenSink(p);
                }
                catch (Exception e) when (e is not OperationCanceledException) { error = e; }
                if (error is null) error = await StreamAsync(p, session!, ct).ConfigureAwait(false);

                var since = Interlocked.Exchange(ref _since, 0);
                if (ct.IsCancellationRequested) return; // stopped on purpose; StopAsync sets the status
                error ??= CameraException.Of(CameraError.StreamFinished);
                _log.LogWarning(error, "Stream ended: {Reason}", error.Message);
                ClearPreview();
                if (since != 0)
                {
                    var sinceTime = DateTimeOffset.UnixEpoch.AddTicks(since / 100);
                    if (DateTimeOffset.UtcNow - sinceTime > _timing.WorkedAfter) attempt = 0;
                    StreamLost?.Invoke(error);
                }
                if (!Current.Reconnect || !CameraException.IsRetryable(error))
                {
                    SetStatus(StreamState.Error, Messages.ErrorPrefix + error.Message);
                    return;
                }
                if (!await CountdownAsync(Backoff(attempt), error, ct).ConfigureAwait(false)) return;
                SetStatus(StreamState.Connecting, Messages.Connecting);
            }
        }
        finally
        {
            if (session is not null)
            {
                // Read after the cancellation that ended this run: RestartAsync sets it before stopping.
                if (ct.IsCancellationRequested && Volatile.Read(ref _keepSink)) Volatile.Write(ref _keptSink, session);
                else await session.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Doubles from BackoffBase up to BackoffMax.</summary>
    internal TimeSpan Backoff(int attempt)
    {
        var d = _timing.BackoffBase;
        for (var i = 0; i < attempt && d < _timing.BackoffMax; i++) d *= 2;
        return d < _timing.BackoffMax ? d : _timing.BackoffMax;
    }

    /// <summary>Shows a reconnect timer; false means the stream was stopped meanwhile.</summary>
    private async Task<bool> CountdownAsync(TimeSpan wait, Exception cause, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + wait;
        for (var left = wait; left > TimeSpan.Zero; left = deadline - DateTime.UtcNow)
        {
            var secs = (int)((left + TimeSpan.FromSeconds(1) - TimeSpan.FromTicks(1)).TotalSeconds);
            SetStatus(StreamState.Reconnecting, string.Format(Messages.ReconnectingFormat, secs, cause.Message));
            var step = left < TimeSpan.FromSeconds(1) ? left : TimeSpan.FromSeconds(1);
            if (!await Waiting.SleepAsync(step, ct).ConfigureAwait(false)) return false;
        }
        return true;
    }

    /// <summary>Creates the virtual camera and keeps <see cref="Consumer"/> current until it is closed.</summary>
    private SinkSession OpenSink(Preferences p)
    {
        var size = FrameSize.Parse(p.Size);
        var sink = _sinks.Open(size, p.Source);
        // Not linked to the run: a restart hands the virtual camera to the next run, and its consumer must stay watched.
        var watch = new CancellationTokenSource();
        var watcher = Task.Run(async () =>
        {
            do
            {
                Volatile.Write(ref _consumer, sink.IsConnected ? (int)ConsumerState.InUse : (int)ConsumerState.NotInUse);
            }
            while (await Waiting.SleepAsync(_timing.ConsumerPoll, watch.Token).ConfigureAwait(false));
        });
        return new SinkSession(sink, size, p.Source, watch, watcher, () => Volatile.Write(ref _consumer, (int)ConsumerState.NoCamera));
    }

    private sealed class SinkSession(IFrameSink sink, FrameSize size, string source, CancellationTokenSource watch, Task watcher, Action onClosed)
        : IAsyncDisposable
    {
        public IFrameSink Sink { get; } = sink;

        /// <summary>Whether a run with these settings can keep using this virtual camera (same size, same kind of sink).</summary>
        public bool Fits(Preferences p) => FrameSize.Parse(p.Size) == size && p.Source == source;

        public async ValueTask DisposeAsync()
        {
            await watch.CancelAsync().ConfigureAwait(false);
            await watcher.ConfigureAwait(false);
            watch.Dispose();
            onClosed();
            Sink.Dispose();
        }
    }

    /// <summary>
    /// Runs the source once, or repeatedly when PauseIdle pauses it for lack of
    /// viewers. Returns the error that ended it (null if it just returned).
    /// </summary>
    private async Task<Exception?> StreamAsync(Preferences p, SinkSession session, CancellationToken ct)
    {
        var size = FrameSize.Parse(p.Size);
        bool InUse() => Consumer == ConsumerState.InUse;
        while (true)
        {
            if (p.PauseIdle && !InUse())
            {
                SetStatus(StreamState.Idle, Messages.Idle);
                ClearPreview();
                if (!await Waiting.WaitForAsync(_timing.ConsumerPoll, InUse, ct).ConfigureAwait(false)) return null;
                SetStatus(StreamState.Connecting, Messages.Connecting);
            }
            using var srcCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var idled = false;
            Task? idleWatcher = null;
            if (p.PauseIdle)
            {
                // Stop the phone once nobody has used the camera for IdleGrace.
                idleWatcher = Task.Run(async () =>
                {
                    if (await Waiting.WaitForAsync(_timing.ConsumerPoll, Waiting.UnusedFor(InUse, _timing.IdleGrace), srcCts.Token).ConfigureAwait(false))
                    {
                        Volatile.Write(ref idled, true);
                        await srcCts.CancelAsync().ConfigureAwait(false);
                    }
                });
            }
            Exception? error = null;
            // Registered before the adjustments are read: a change made meanwhile either is read here or sees this output.
            var output = new FrameOutput(this, session.Sink, p, size);
            Volatile.Write(ref _output, output);
            try
            {
                var run = p.WithPanel(Current); // picture, white balance and focus changes applied live since the stream started
                output.Preferences = run;
                await _source.RunAsync(run, output, srcCts.Token).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                error = e;
            }
            finally
            {
                Interlocked.CompareExchange(ref _output, null, output);
                await output.ReleaseBlurAsync().ConfigureAwait(false);
                output.ReleaseFraming();
            }
            await srcCts.CancelAsync().ConfigureAwait(false);
            if (idleWatcher is not null) await idleWatcher.ConfigureAwait(false);
            if (ct.IsCancellationRequested || !Volatile.Read(ref idled)) return error is OperationCanceledException ? null : error;
            Interlocked.Exchange(ref _since, 0);
            _log.LogInformation("No application uses the camera: pausing the phone");
        }
    }

    // ---- called by FrameOutput ----

    internal void Delivered(Thumbnail? preview, bool first, FrameSize size, string fps)
    {
        Interlocked.Increment(ref _framesIn);
        if (preview is not null)
        {
            Volatile.Write(ref _preview, preview);
            FrameAvailable?.Invoke();
        }
        if (first)
        {
            Interlocked.Exchange(ref _since, (DateTimeOffset.UtcNow - DateTimeOffset.UnixEpoch).Ticks * 100);
            SetStatus(StreamState.Streaming, string.Format(Messages.StreamingFormat, size, fps));
        }
    }

    internal void AddBytes(long n) => Interlocked.Add(ref _bytesIn, n);

    internal void ReportBlurFailed(string reason)
    {
        BlurFailed?.Invoke(reason);
        _ = DisableBlurAsync();
    }

    private async Task DisableBlurAsync()
    {
        if (!Current.BackgroundBlur) return;
        try
        {
            await UpdateAsync(p => p.BackgroundBlur ? p with { BackgroundBlur = false } : p).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Could not save disabling background blur after error; turning it off in memory");
            lock (_settingsGate)
            {
                if (!_settings.BackgroundBlur) return;
                _settings = _settings with { BackgroundBlur = false };
            }
            Interlocked.Increment(ref _settingsSeq);
        }
    }
}

/// <summary>Where a source delivers decoded frames.</summary>
public sealed partial class FrameOutput
{
    private readonly CameraController _camera;
    private readonly IFrameSink _sink;
    private Video.BackgroundBlur? _blur;
    private bool _blurInitFailed;
    internal ValueTask ReleaseBlurAsync() => _blur?.DisposeAsync() ?? ValueTask.CompletedTask;
    private long _nextPreview;
    private bool _started;

    internal FrameOutput(CameraController camera, IFrameSink sink, Preferences preferences, FrameSize size)
    {
        _camera = camera;
        _sink = sink;
        Preferences = preferences;
        Size = size;
    }

    public Preferences Preferences { get; internal set; }

    /// <summary>The picture adjustments as they are now; they may change while the stream runs.</summary>
    public Video.PictureSettings Picture => Video.PictureSettings.From(_camera.Current);

    /// <summary>
    /// Set by a decoder that reads <see cref="Picture"/> for every frame, so picture changes need no restart.
    /// A decoder that bakes the adjustments in at start (ffmpeg) leaves it false.
    /// </summary>
    public bool LivePicture { get => Volatile.Read(ref _livePicture); set => Volatile.Write(ref _livePicture, value); }
    private bool _livePicture;

    /// <summary>
    /// Set by a source that follows white balance and focus changes while it runs, so they need no restart. Such a source
    /// sets <see cref="CameraControls"/> once it can send them, and then sends whatever <see cref="Settings"/> holds if it
    /// differs from what it started with (a change made before that is not lost).
    /// </summary>
    public bool LiveCameraControls { get => Volatile.Read(ref _liveCameraControls); set => Volatile.Write(ref _liveCameraControls, value); }
    private bool _liveCameraControls;

    /// <summary>Sends white balance and focus (from the given settings) to the running camera; null while it cannot.</summary>
    public Func<Preferences, Task>? CameraControls { get => Volatile.Read(ref _cameraControls); set => Volatile.Write(ref _cameraControls, value); }
    private Func<Preferences, Task>? _cameraControls;

    /// <summary>The settings as they are now (they may have changed since the source started).</summary>
    public Preferences Settings => _camera.Current;

    /// <summary>Tells the app what the phone camera supports.</summary>
    public void ReportCapabilities(CameraCapabilities capabilities) => _camera.SetCapabilities(capabilities);

    /// <summary>The frame size the sink expects.</summary>
    public FrameSize Size { get; }

    /// <summary>Passes one BGR24 frame to the virtual camera and updates the statistics and the preview.</summary>
    public void Deliver(ReadOnlySpan<byte> frame)
    {
        var settings = Settings;
        frame = CropFrame(frame, settings); // Crop first so blur sees the picture sent to the sink.
        if (!settings.BackgroundBlur) _blurInitFailed = false;
        if (_blur == null && !_blurInitFailed && settings.BackgroundBlur && _camera.CreateSegmenter is { } create)
        {
            try
            {
                _blur = new Video.BackgroundBlur(Size, create, _camera.Log, _camera.ReportBlurFailed);
            }
            catch (Exception e)
            {
                _blurInitFailed = true;
                _camera.Log.LogError(e, "Failed to initialize background blur; disabling background blur");
                _camera.ReportBlurFailed(e.Message);
            }
        }
        if (_blur != null) frame = _blur.Process(frame, settings);
        _sink.Send(frame);
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        Thumbnail? preview = null;
        if (now >= _nextPreview)
        {
            preview = Thumbnail.Create(frame, Size.Width, Size.Height);
            _nextPreview = now + (long)(_camera.Timing.PreviewEvery.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
        }
        var first = !_started;
        _started = true;
        _camera.Delivered(preview, first, Size, Preferences.FPS);
    }

    /// <summary>Wraps the compressed input so the statistics can show its bitrate.</summary>
    public Stream Counted(Stream input) => new CountingStream(input, _camera.AddBytes);
}
