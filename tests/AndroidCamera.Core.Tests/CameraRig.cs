using AndroidCamera.Core;
using AndroidCamera.Core.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;

namespace AndroidCamera.Core.Tests;

/// <summary>Records frames and lets tests decide whether an application watches.</summary>
public sealed class FakeSink : IFrameSink, IFrameSinkFactory
{
    private long _frames;
    private int _closed;
    private int _opens;
    public long Frames => Interlocked.Read(ref _frames);
    public int Closed => Volatile.Read(ref _closed);
    public int Opens => Volatile.Read(ref _opens);
    public volatile bool Watched;

    public void Send(ReadOnlySpan<byte> frame) => Interlocked.Increment(ref _frames);
    public bool IsConnected => Watched;
    public void Dispose() => Interlocked.Increment(ref _closed);
    public IFrameSink Open(FrameSize size) { Interlocked.Increment(ref _opens); return this; }
}

public delegate Task SourceStep(FrameOutput output, CancellationToken ct);

/// <summary>A camera on fake collaborators. Each call to the source runs the next script step; the last step repeats.</summary>
public sealed class CameraRig : IFrameSource, IPreferencesPersistence, IAsyncDisposable
{
    private readonly SourceStep[] _steps;
    private int _calls;
    private int _lost;
    private readonly object _gate = new();
    public readonly List<Preferences> Saved = [];
    public Exception? PersistError;
    public readonly FakeSink Sink = new();
    public readonly CameraController Camera;

    public static readonly CameraTiming TestTiming = new()
    {
        BackoffBase = TimeSpan.FromMilliseconds(20),
        BackoffMax = TimeSpan.FromMilliseconds(40),
        WorkedAfter = TimeSpan.FromHours(1),
        IdleGrace = TimeSpan.FromMilliseconds(60),
        ConsumerPoll = TimeSpan.FromMilliseconds(5),
        PreviewEvery = TimeSpan.FromMilliseconds(25),
    };

    public CameraRig(Preferences prefs, CameraTiming? timing = null, params SourceStep[] steps)
        : this(prefs, timing, null, steps) { }

    public CameraRig(Preferences prefs, CameraTiming? timing, Func<Video.IPersonSegmenter>? createSegmenter, params SourceStep[] steps)
    {
        _steps = steps;
        Camera = new CameraController(this, Sink, this, timing ?? TestTiming, prefs, NullLogger<CameraController>.Instance, createSegmenter);
        Camera.StreamLost += _ => Interlocked.Increment(ref _lost);
    }

    public int Calls => Volatile.Read(ref _calls);
    public int Lost => Volatile.Read(ref _lost);

    public Task RunAsync(Preferences preferences, FrameOutput output, CancellationToken ct)
    {
        var i = Interlocked.Increment(ref _calls) - 1;
        return _steps[Math.Min(i, _steps.Length - 1)](output, ct);
    }

    public void Persist(Preferences old, Preferences next)
    {
        lock (_gate)
        {
            Saved.Add(next);
            if (PersistError is not null) throw PersistError;
        }
    }

    /// <summary>Delivers frames until cancelled, or until n frames were sent (then fails with <paramref name="fail"/>).</summary>
    public static SourceStep StreamFor(int n, Exception? fail) => async (output, ct) =>
    {
        var frame = new byte[output.Size.FrameBytes];
        for (var i = 0; n < 0 || i < n; i++)
        {
            ct.ThrowIfCancellationRequested();
            output.Deliver(frame);
            await Task.Delay(2, ct);
        }
        if (fail is not null) throw fail;
    };

    public static SourceStep FailWith(Exception error) => (_, _) => Task.FromException(error);

    public async Task WaitStateAsync(StreamState want) =>
        await WaitForAsync(() => Camera.Status.State == want, "state " + want);

    public async Task WaitForAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"timed out waiting for {what}; state {Camera.Status}");
            await Task.Delay(1);
        }
    }

    public ValueTask DisposeAsync() => Camera.DisposeAsync();
}
