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
public sealed class CameraController : IAsyncDisposable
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

    public CameraController(IFrameSource source, IFrameSinkFactory sinks, IPreferencesPersistence persistence,
        CameraTiming timing, Preferences initial, ILogger<CameraController> log)
    {
        _source = source;
        _sinks = sinks;
        _persistence = persistence;
        _timing = timing;
        _settings = initial;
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
    /// follows them live (<see cref="FrameOutput.LivePicture"/>) without a restart.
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
            if (next.StreamPart != old.StreamPart && NeedsRestart(old, next))
            {
                Enqueue(async () =>
                {
                    if (IsRunning)
                    {
                        await StopAsync().ConfigureAwait(false);
                        await StartAsync().ConfigureAwait(false);
                    }
                });
            }
            return next;
        }
        finally
        {
            _applyGate.Release();
        }
    }

    /// <summary>
    /// A change of picture adjustments alone needs no restart when the running decoder follows them live,
    /// or when no source runs right now (the next run starts with the current adjustments).
    /// </summary>
    private bool NeedsRestart(Preferences old, Preferences next) =>
        !next.SameStreamExceptPicture(old) || Volatile.Read(ref _output) is { LivePicture: false };

    private bool IsRunning => _streamTask is { IsCompleted: false };

    private void SetStatus(StreamState state, string text) => Volatile.Write(ref _status, new CameraStatus(state, text));

    private void ClearPreview() => Volatile.Write(ref _preview, null);

    /// <summary>Launches the stream with the current settings. Worker only.</summary>
    private Task StartAsync()
    {
        if (IsRunning) return Task.CompletedTask;
        var p = Current;
        SetStatus(StreamState.Connecting, Messages.Connecting);
        ClearPreview();
        var cts = new CancellationTokenSource();
        _cts = cts;
        Volatile.Write(ref _live, 1);
        _streamTask = Task.Run(async () =>
        {
            try { await RunAsync(p, cts.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _log.LogError(e, "Stream task crashed");
                SetStatus(StreamState.Error, Messages.ErrorPrefix + e.Message);
            }
            finally { Volatile.Write(ref _live, 0); }
        });
        return Task.CompletedTask;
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
    private async Task RunAsync(Preferences p, CancellationToken ct)
    {
        SinkSession? session = null;
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                Exception? error = null;
                try
                {
                    session ??= OpenSink(p, ct);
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
            if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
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
    private SinkSession OpenSink(Preferences p, CancellationToken ct)
    {
        var size = FrameSize.Parse(p.Size);
        var sink = _sinks.Open(size, p.Source);
        var watch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watcher = Task.Run(async () =>
        {
            do
            {
                Volatile.Write(ref _consumer, sink.IsConnected ? (int)ConsumerState.InUse : (int)ConsumerState.NotInUse);
            }
            while (await Waiting.SleepAsync(_timing.ConsumerPoll, watch.Token).ConfigureAwait(false));
        });
        return new SinkSession(sink, watch, watcher, () => Volatile.Write(ref _consumer, (int)ConsumerState.NoCamera));
    }

    private sealed class SinkSession(IFrameSink sink, CancellationTokenSource watch, Task watcher, Action onClosed) : IAsyncDisposable
    {
        public IFrameSink Sink { get; } = sink;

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
                var run = p.WithPicture(Current); // picture changes applied live since the stream started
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
}

/// <summary>Where a source delivers decoded frames.</summary>
public sealed class FrameOutput
{
    private readonly CameraController _camera;
    private readonly IFrameSink _sink;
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

    /// <summary>The frame size the sink expects.</summary>
    public FrameSize Size { get; }

    /// <summary>Passes one BGR24 frame to the virtual camera and updates the statistics and the preview.</summary>
    public void Deliver(ReadOnlySpan<byte> frame)
    {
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
