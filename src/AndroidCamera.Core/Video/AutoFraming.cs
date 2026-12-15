using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace AndroidCamera.Core.Video;

/// <summary>What auto framing is doing, for the panel.</summary>
/// <param name="Active">Auto framing is on and running.</param>
/// <param name="Faces">People framed by the last detection.</param>
/// <param name="Zoom">How much the crop magnifies right now (1 is the whole picture).</param>
/// <param name="DetectionsPerSecond">How often faces are looked for; lowered when detection is slow.</param>
public sealed record AutoFramingStatus(bool Active, int Faces, double Zoom, double DetectionsPerSecond)
{
    public static AutoFramingStatus Off { get; } = new(false, 0, 1, 0);
}

/// <summary>
/// Keeps the people in view centred by cropping and scaling up part of each frame (auto framing). Owned by one source run;
/// <see cref="Process"/> runs on the frame thread and never waits for detection: faces are looked for on a thread of
/// its own, a few times a second, in a downscaled copy of the frame, and the crop follows the latest result smoothly
/// (<see cref="FramingMotion"/>). When detection is slow the rate drops instead of frames. Any error turns auto framing
/// off (<paramref name="onError"/>) and frames pass through unchanged.
/// </summary>
internal sealed class AutoFraming(FrameSize size, Func<IFaceDetector> create, ILogger log, Action<string> onError) : IDisposable
{
    /// <summary>The normal detection rate.</summary>
    public const double TargetRate = 8;

    /// <summary>The slowest rate when detection is slow, so the crop still follows.</summary>
    public const double MinimumRate = 1;

    /// <summary>The detection thread may be busy at most 1/BudgetFactor of the time (about 8% of one core).</summary>
    public const double BudgetFactor = 12;

    private static readonly double TicksPerSecond = Stopwatch.Frequency;

    private readonly FramingMotion _motion = new(size);
    private readonly CropScaler _scaler = new(size);
    private readonly byte[] _sample = new byte[FaceDetection.InputPixels * 3];
    private readonly SemaphoreSlim _wake = new(0);
    private Thread? _thread;
    private volatile bool _stop;

    // Frame thread.
    private long _lastTick, _nextDetection;
    private bool _wasEnabled, _failed;
    private int _faces;
    private CropRect _requestContent;

    // Shared with the detection thread.
    private int _busy;
    private Result? _result;
    private volatile string? _error;
    private long _interval = (long)(TicksPerSecond / TargetRate);
    private AutoFramingStatus _status = AutoFramingStatus.Off;

    private sealed record Result(List<FaceBox> Faces, CropRect Content);

    public AutoFramingStatus Status => Volatile.Read(ref _status);

    /// <summary>Returns the frame to send: cropped and scaled while auto framing frames someone, otherwise the frame itself.</summary>
    public ReadOnlySpan<byte> Process(ReadOnlySpan<byte> frame, Preferences settings)
    {
        bool enabled = settings.AutoFraming;
        if (_failed)
        {
            if (enabled) return frame;
            _failed = false; // turned off after the error: a later "on" tries again
            _error = null;
            Volatile.Write(ref _busy, 0);
        }
        try
        {
            return Frame(frame, settings, enabled);
        }
        catch (Exception e)
        {
            log.LogError(e, "Auto framing failed on the frame thread");
            Fail(e.Message);
            return frame;
        }
    }

    private ReadOnlySpan<byte> Frame(ReadOnlySpan<byte> frame, Preferences settings, bool enabled)
    {
        long now = Stopwatch.GetTimestamp();
        double dt = _lastTick == 0 ? 0 : (now - _lastTick) / TicksPerSecond;
        _lastTick = now;

        if (enabled != _wasEnabled)
        {
            _wasEnabled = enabled;
            if (enabled)
            {
                log.LogInformation("Auto framing on ({Size}, tightness {Tightness}, speed {Speed}, max zoom {MaxZoom}%)",
                    size, settings.FramingTightness, settings.FramingSpeed, settings.FramingMaxZoom);
                StartThread();
                _nextDetection = now;
            }
            else
            {
                log.LogInformation("Auto framing off; returning to the whole picture");
                _motion.Release();
                Interlocked.Exchange(ref _result, null);
                _faces = 0;
            }
        }

        if (_error is { } error)
        {
            Fail(error);
            return frame;
        }

        if (enabled)
        {
            if (Interlocked.Exchange(ref _result, null) is { } result)
            {
                _faces = FramingGeometry.SelectSubjects(result.Faces).Count;
                CropRect? framing = _faces > 0 ? FramingGeometry.Target(result.Faces, size, result.Content, FramingOptions.From(settings)) : null;
                _motion.Observe(framing, result.Content, now / TicksPerSecond);
            }
            if (Volatile.Read(ref _busy) == 0 && now >= _nextDetection)
            {
                _requestContent = FramingGeometry.FindContent(frame, size);
                FaceDetection.Sample(frame, size, _sample);
                Volatile.Write(ref _busy, 1);
                _wake.Release();
                _nextDetection = now + Interlocked.Read(ref _interval);
            }
        }

        if (_motion.AtRest)
        {
            Publish(enabled, 1);
            return frame;
        }
        var crop = _motion.Step(dt, Math.Clamp(settings.FramingSpeed, 0, 100) / 100.0);
        Publish(enabled, crop.ZoomOf(size));
        return crop.IsFull(size) ? frame : _scaler.Apply(frame, crop);
    }

    private void Publish(bool enabled, double zoom)
    {
        var status = enabled
            ? new AutoFramingStatus(true, _faces, Math.Round(zoom, 2), Math.Round(TicksPerSecond / Interlocked.Read(ref _interval), 1))
            : AutoFramingStatus.Off with { Zoom = Math.Round(zoom, 2) };
        if (status != _status) Volatile.Write(ref _status, status);
    }

    private void Fail(string reason)
    {
        if (_failed) return;
        _failed = true;
        _motion.Reset();
        _faces = 0;
        Publish(false, 1);
        log.LogWarning("Auto framing turned off after an error; the stream continues unchanged: {Reason}", reason);
        onError(reason);
    }

    private void StartThread()
    {
        if (_thread != null) return;
        _thread = new Thread(DetectLoop) { IsBackground = true, Name = "Auto framing", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    private void DetectLoop()
    {
        var input = new float[3 * FaceDetection.InputPixels];
        var scores = new float[2 * FaceDetection.Anchors];
        var boxes = new float[4 * FaceDetection.Anchors];
        IFaceDetector? model = null;
        double average = 0;
        try
        {
            while (true)
            {
                _wake.Wait();
                if (_stop) return;
                try
                {
                    if (model == null)
                    {
                        var load = Stopwatch.StartNew();
                        model = create();
                        log.LogInformation("Auto framing face detector loaded in {Ms:0} ms", load.Elapsed.TotalMilliseconds);
                    }
                    var started = Stopwatch.GetTimestamp();
                    FaceDetection.Normalize(_sample, input);
                    model.Detect(input, scores, boxes);
                    var faces = FaceDetection.Decode(scores, boxes, size);
                    double seconds = (Stopwatch.GetTimestamp() - started) / TicksPerSecond;
                    Volatile.Write(ref _result, new Result(faces, _requestContent));
                    average = average == 0 ? seconds : 0.8 * average + 0.2 * seconds;
                    Adapt(average);
                }
                catch (Exception e)
                {
                    log.LogError(e, "Auto framing face detection failed");
                    DisposeModel(model);
                    model = null;
                    _error = e.Message;
                }
                finally
                {
                    // After an error the detector stays idle until auto framing is turned off and on again.
                    if (_error == null) Volatile.Write(ref _busy, 0);
                }
            }
        }
        finally
        {
            DisposeModel(model);
        }
    }

    private void DisposeModel(IFaceDetector? model)
    {
        try { model?.Dispose(); }
        catch (Exception e) { log.LogWarning(e, "Failed to dispose face detector"); }
    }

    /// <summary>Keeps detection within its CPU budget: a slow detection lowers the rate (never below the minimum).</summary>
    private void Adapt(double seconds)
    {
        double period = Math.Clamp(seconds * BudgetFactor, 1 / TargetRate, 1 / MinimumRate);
        long interval = (long)(period * TicksPerSecond);
        long previous = Interlocked.Exchange(ref _interval, interval);
        double before = TicksPerSecond / previous, after = 1 / period;
        if (Math.Abs(after - before) >= 0.25 * before)
            log.LogInformation("Auto framing detection rate {Rate:0.0}/s (detection takes {Ms:0.0} ms)", after, seconds * 1000);
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Release();
        if (_thread is { } thread && !thread.Join(TimeSpan.FromSeconds(2)))
            log.LogWarning("Auto framing detection did not stop in time; it ends after the current detection");
        if (_wasEnabled) log.LogInformation("Auto framing stopped with the stream");
    }
}
