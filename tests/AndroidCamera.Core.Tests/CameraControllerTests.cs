using AndroidCamera.Core;

namespace AndroidCamera.Core.Tests;

public class CameraControllerTests
{
    private static CameraRig Rig(Preferences? p = null, params SourceStep[] steps) => new(p ?? Preferences.Defaults, null, steps);

    [Fact]
    public async Task StartStreamStop()
    {
        await using var r = Rig(null, CameraRig.StreamFor(-1, null));
        r.Camera.RequestStart();
        await r.WaitStateAsync(StreamState.Streaming);
        await r.WaitForAsync(() => r.Camera.Preview != null && r.Sink.Frames > 3, "frames and preview");
        Assert.NotEqual(0, r.Camera.SinceUnixNanos);
        r.Camera.RequestStop();
        await r.WaitStateAsync(StreamState.Stopped);
        await r.WaitForAsync(() => !r.Camera.Live && r.Sink.Closed == 1, "sink closed");
        Assert.Null(r.Camera.Preview);
        Assert.Equal(ConsumerState.NoCamera, r.Camera.Consumer);
    }

    [Fact]
    public async Task ReconnectKeepsTheSink()
    {
        var broken = new IOException("cable pulled");
        await using var r = Rig(null, CameraRig.StreamFor(3, broken), CameraRig.FailWith(broken), CameraRig.StreamFor(-1, null));
        r.Camera.RequestStart();
        await r.WaitStateAsync(StreamState.Reconnecting);
        await r.WaitForAsync(() => r.Calls >= 3 && r.Camera.Status.State == StreamState.Streaming, "third attempt streams");
        Assert.Equal(1, r.Sink.Opens); // the virtual camera is opened once across reconnects
        Assert.Equal(1, r.Lost);       // only the stream that had frames is reported lost
        Assert.Equal(0, r.Sink.Closed);
    }

    [Fact]
    public async Task FatalErrorDoesNotRetry()
    {
        await using var r = Rig(null, CameraRig.FailWith(CameraException.Of(CameraError.NoFFmpeg)));
        r.Camera.RequestStart();
        await r.WaitStateAsync(StreamState.Error);
        await r.WaitForAsync(() => !r.Camera.Live, "stream task to end");
        await Task.Delay(3 * (int)CameraRig.TestTiming.BackoffMax.TotalMilliseconds);
        Assert.Equal(1, r.Calls);
    }

    [Fact]
    public async Task ReconnectDisabled()
    {
        await using var r = Rig(Preferences.Defaults with { Reconnect = false }, CameraRig.FailWith(new IOException("gone")));
        r.Camera.RequestStart();
        await r.WaitStateAsync(StreamState.Error);
        Assert.Equal(Messages.ErrorPrefix + "gone", r.Camera.Status.Text);
    }

    [Fact]
    public async Task StopDuringCountdown()
    {
        var timing = CameraRig.TestTiming with { BackoffBase = TimeSpan.FromHours(1), BackoffMax = TimeSpan.FromHours(1) };
        await using var r = new CameraRig(Preferences.Defaults, timing, CameraRig.FailWith(new IOException("gone")));
        r.Camera.RequestStart();
        await r.WaitStateAsync(StreamState.Reconnecting);
        Assert.StartsWith("Reconnecting in 3600 s", r.Camera.Status.Text);
        r.Camera.RequestStop();
        await r.WaitStateAsync(StreamState.Stopped);
        await r.WaitForAsync(() => !r.Camera.Live, "stream task to end");
    }

    [Fact]
    public async Task PauseWhenUnused()
    {
        await using var r = Rig(Preferences.Defaults with { PauseIdle = true }, CameraRig.StreamFor(-1, null));
        r.Camera.RequestStart();
        await r.WaitStateAsync(StreamState.Idle);
        await Task.Delay(30);
        Assert.Equal(0, r.Calls); // the phone must not start without a viewer
        r.Sink.Watched = true;
        await r.WaitStateAsync(StreamState.Streaming);
        r.Sink.Watched = false;
        await r.WaitStateAsync(StreamState.Idle); // after IdleGrace
        Assert.Equal(1, r.Calls);
        Assert.Equal(1, r.Sink.Opens);
        Assert.Equal(0, r.Lost); // a pause is not a lost stream
        r.Sink.Watched = true;
        await r.WaitForAsync(() => r.Calls == 2 && r.Camera.Status.State == StreamState.Streaming, "resume");
    }

    [Fact]
    public async Task ApplyRestartsOnlyForStreamSettings()
    {
        await using var r = Rig(null, CameraRig.StreamFor(-1, null));
        r.Camera.RequestStart();
        await r.WaitStateAsync(StreamState.Streaming);

        var p = r.Camera.Current with { CloseToTray = false };
        await r.Camera.ApplyAsync(p);
        await Task.Delay(20);
        Assert.Equal(1, r.Calls); // an app-only setting must not restart the stream

        p = p with { Mirror = true };
        await r.Camera.ApplyAsync(p);
        await r.WaitForAsync(() => r.Calls == 2 && r.Camera.Status.State == StreamState.Streaming, "restart");
        Assert.Equal(p, r.Camera.Current);
        Assert.Equal(2, r.Camera.SettingsSequence);
        Assert.Equal(2, r.Saved.Count);
    }

    [Fact]
    public async Task TogglingBlurKeepsTheSourceAndVirtualCameraOpen()
    {
        await using var rig = new CameraRig(Preferences.Defaults, null, CameraRig.StreamFor(-1, null));
        rig.Camera.RequestStart();
        await rig.WaitStateAsync(StreamState.Streaming);
        foreach (var enable in new[] { true, false })
        {
            await rig.Camera.UpdateAsync(p => p with { BackgroundBlur = enable, BlurStrength = 80 });
            var frames = rig.Sink.Frames;
            await rig.WaitForAsync(() => rig.Sink.Frames > frames + 2, "frames after toggle");
            Assert.Equal(1, rig.Calls);
            Assert.Equal(1, rig.Sink.Opens);
            Assert.Equal(0, rig.Sink.Closed);
        }
    }

    [Fact]
    public async Task PictureChangesReachALiveDecoderWithoutRestart()
    {
        FrameOutput? seen = null;
        SourceStep live = async (output, ct) =>
        {
            seen = output;
            output.LivePicture = true; // like the Media Foundation decoder
            try { await CameraRig.StreamFor(-1, null)(output, ct); }
            finally { output.LivePicture = false; }
        };
        await using var r = Rig(null, live);
        r.Camera.RequestStart();
        await r.WaitStateAsync(StreamState.Streaming);

        await r.Camera.ApplyAsync(r.Camera.Current with { Zoom = 150, Mirror = true, Light = 10, Contrast = 120, Color = 80 });
        await Task.Delay(30);
        Assert.Equal(1, r.Calls); // no restart
        Assert.Equal(new AndroidCamera.Core.Video.PictureSettings(150, true, 10, 120, 80), seen!.Picture);

        await r.Camera.ApplyAsync(r.Camera.Current with { Zoom = 200, Rate = 12 }); // a stream setting still restarts
        await r.WaitForAsync(() => r.Calls == 2, "restart");
    }

    [Fact]
    public async Task ANewRunStartsWithThePictureAppliedMeanwhile()
    {
        var drop = new TaskCompletionSource();
        Preferences? secondRun = null;
        SourceStep first = async (output, ct) =>
        {
            output.LivePicture = true;
            output.Deliver(new byte[output.Size.FrameBytes]);
            await drop.Task.WaitAsync(ct);
            output.LivePicture = false;
            throw new IOException("cable pulled");
        };
        SourceStep second = (output, ct) =>
        {
            secondRun = output.Preferences;
            return CameraRig.StreamFor(-1, null)(output, ct);
        };
        await using var r = Rig(null, first, second);
        r.Camera.RequestStart();
        await r.WaitStateAsync(StreamState.Streaming);
        await r.Camera.ApplyAsync(r.Camera.Current with { Zoom = 180, Mirror = true }); // applied live
        Assert.Equal(1, r.Calls);
        drop.SetResult(); // the stream drops and reconnects with the same stream settings
        await r.WaitForAsync(() => secondRun is not null, "reconnect");
        Assert.Equal(180, secondRun!.Zoom);
        Assert.True(secondRun.Mirror);
    }

    [Fact]
    public void PictureFieldsAreSeparateFromTheStream()
    {
        var p = Preferences.Defaults with { Zoom = 180, Mirror = true, Light = -5, Contrast = 90, Color = 150 };
        Assert.True(p.SameStreamExceptPicture(Preferences.Defaults));
        Assert.True((p with { Autostart = true }).SameStreamExceptPicture(Preferences.Defaults));
        Assert.False((p with { Rate = 4 }).SameStreamExceptPicture(Preferences.Defaults));
        Assert.Equal(p, Preferences.Defaults.WithPicture(p));
        Assert.Equal(Preferences.Defaults, p.WithPicture(Preferences.Defaults));
    }

    /// <summary>A source like AndroidSource: follows white balance and focus live and records what it was sent.</summary>
    private static SourceStep LiveControls(List<Preferences> sent, bool live = true) => async (output, ct) =>
    {
        output.LiveCameraControls = live;
        output.LivePicture = true;
        if (live)
        {
            output.CameraControls = p =>
            {
                lock (sent) sent.Add(p);
                return Task.CompletedTask;
            };
        }
        await CameraRig.StreamFor(-1, null)(output, ct);
    };

    [Fact]
    public async Task WhiteBalanceAndFocusChangeLiveWithoutRestartingTheStream()
    {
        var sent = new List<Preferences>();
        await using var r = Rig(null, LiveControls(sent));
        r.Camera.RequestStart();
        await r.WaitStateAsync(StreamState.Streaming);
        await r.Camera.UpdateAsync(p => p with { WhiteBalance = WhiteBalanceChoice.Manual, WhiteBalanceKelvin = 3200 });
        await r.Camera.UpdateAsync(p => p with { Focus = FocusChoice.Manual, FocusPosition = 40 });
        await r.Camera.UpdateAsync(p => p with { Zoom = 150 }); // picture only: no message to the camera
        await Task.Delay(50);
        Assert.Equal(1, r.Calls); // never restarted
        Assert.Equal(1, r.Sink.Opens);
        Assert.Equal(0, r.Sink.Closed);
        lock (sent)
        {
            Assert.Equal(2, sent.Count);
            Assert.Equal("manual:3200", sent[0].ServerWhiteBalance);
            Assert.Equal("manual:40", sent[1].ServerFocus);
        }
    }

    [Fact]
    public async Task ExposureLocksAndUnlocksLiveWithoutRestarting()
    {
        var sent = new List<Preferences>();
        await using var r = Rig(null, LiveControls(sent));
        r.Camera.RequestStart();
        await r.WaitStateAsync(StreamState.Streaming);

        await r.Camera.UpdateAsync(p => p with { ExposureLocked = true });
        Assert.True(r.Camera.Current.ExposureLocked);
        await r.Camera.UpdateAsync(p => p with { ExposureLocked = false });
        Assert.False(r.Camera.Current.ExposureLocked);

        Assert.Equal([true, false], sent.Select(p => p.ExposureLocked));
        Assert.Equal(1, r.Calls);
        Assert.Equal(1, r.Sink.Opens);
        Assert.Equal(0, r.Sink.Closed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASourceWithoutLiveControlsRestartsButKeepsTheVirtualCamera(bool exposure)
    {
        await using var r = Rig(null, LiveControls([], live: false));
        r.Camera.RequestStart();
        await r.WaitStateAsync(StreamState.Streaming);
        await r.Camera.UpdateAsync(p => exposure ? p with { ExposureLocked = true } : p with { WhiteBalance = WhiteBalanceChoice.Lock });
        await r.WaitForAsync(() => r.Calls == 2 && r.Camera.Status.State == StreamState.Streaming, "restart");
        Assert.Equal(exposure, r.Camera.Current.ExposureLocked);
        Assert.Equal(1, r.Sink.Opens); // applications keep the same camera
        Assert.Equal(0, r.Sink.Closed);
    }

    [Fact]
    public async Task ARestartKeepsTheVirtualCameraUnlessItsSizeChanges()
    {
        await using var r = Rig(null, CameraRig.StreamFor(-1, null));
        r.Camera.RequestStart();
        await r.WaitStateAsync(StreamState.Streaming);
        await r.Camera.UpdateAsync(p => p with { Rate = 12, FPS = "24" });
        await r.WaitForAsync(() => r.Calls == 2 && r.Camera.Status.State == StreamState.Streaming, "restart");
        Assert.Equal(1, r.Sink.Opens);
        Assert.Equal(0, r.Sink.Closed);
        Assert.Equal(ConsumerState.NotInUse, r.Camera.Consumer); // still watched

        await r.Camera.UpdateAsync(p => p with { Size = "1920x1080" }); // a new size needs a new camera
        await r.WaitForAsync(() => r.Calls == 3 && r.Camera.Status.State == StreamState.Streaming, "restart with a new size");
        Assert.Equal(2, r.Sink.Opens);
        Assert.Equal(1, r.Sink.Closed);

        r.Camera.RequestStop();
        await r.WaitStateAsync(StreamState.Stopped);
        await r.WaitForAsync(() => r.Sink.Closed == 2, "the camera closed on stop");
    }

    [Fact]
    public async Task CapabilitiesAreReportedAndForgottenWhenTheCameraChanges()
    {
        var caps = CameraCapabilities.TryParse("[server] INFO: acam-caps: awb=auto,lock,manual kelvin=2000-10000 af=continuous,lock,manual focus=10.00")!;
        SourceStep report = async (output, ct) =>
        {
            output.ReportCapabilities(caps);
            await CameraRig.StreamFor(-1, null)(output, ct);
        };
        await using var r = Rig(null, report);
        var changes = 0;
        r.Camera.CapabilitiesChanged += () => Interlocked.Increment(ref changes);
        r.Camera.RequestStart();
        await r.WaitForAsync(() => r.Camera.Capabilities is not null, "capabilities");
        Assert.Same(caps, r.Camera.Capabilities);
        await r.Camera.UpdateAsync(p => p with { Lens = "front" });
        Assert.True(r.Camera.Capabilities is null || r.Calls > 1); // cleared, then reported again by the restarted stream
        Assert.True(Volatile.Read(ref changes) >= 2);
    }

    [Fact]
    public void CameraControlFieldsAreSeparateFromTheStream()
    {
        var p = Preferences.Defaults with { WhiteBalance = WhiteBalanceChoice.Manual, WhiteBalanceKelvin = 4000, Focus = FocusChoice.Manual, FocusPosition = 10 };
        Assert.True(p.SameStreamExceptCameraControls(Preferences.Defaults));
        Assert.True((p with { Zoom = 150 }).SameStreamExceptPanel(Preferences.Defaults));
        Assert.False((p with { Zoom = 150 }).SameStreamExceptCameraControls(Preferences.Defaults));
        Assert.False((p with { FPS = "15" }).SameStreamExceptPanel(Preferences.Defaults));
        Assert.Equal(p, Preferences.Defaults.WithCameraControls(p));
        Assert.Equal(Preferences.Defaults, p.WithPanel(Preferences.Defaults));
    }

    [Fact]
    public async Task ConcurrentUpdatesDoNotUndoEachOther()
    {
        await using var r = Rig(null, CameraRig.StreamFor(-1, null));
        await Task.WhenAll(
            r.Camera.UpdateAsync(p => p with { Zoom = 150 }),
            r.Camera.UpdateAsync(p => p with { Rate = 12 }),
            r.Camera.UpdateAsync(p => p with { Mirror = true }));
        Assert.Equal(150, r.Camera.Current.Zoom);
        Assert.Equal(12, r.Camera.Current.Rate);
        Assert.True(r.Camera.Current.Mirror);
    }

    [Fact]
    public async Task ApplyRejectsInvalidAndPersistFailure()
    {
        await using var r = Rig(null, CameraRig.StreamFor(-1, null));
        var ex = await Assert.ThrowsAsync<CameraException>(() => r.Camera.ApplyAsync(Preferences.Defaults with { Zoom = 1000 }));
        Assert.Equal(CameraError.InvalidPrefs, ex.Kind);
        Assert.Empty(r.Saved);

        r.PersistError = new IOException("disk full");
        await Assert.ThrowsAsync<IOException>(() => r.Camera.ApplyAsync(Preferences.Defaults with { Mirror = true }));
        Assert.False(r.Camera.Current.Mirror); // a failed save must not change the settings
    }

    [Fact]
    public async Task Backoff()
    {
        await using var r = new CameraRig(Preferences.Defaults, CameraTiming.Default, CameraRig.StreamFor(-1, null));
        var got = Enumerable.Range(0, 6).Select(i => r.Camera.Backoff(i).TotalSeconds).ToArray();
        Assert.Equal([2, 4, 8, 10, 10, 10], got);
    }

    [Fact]
    public async Task UnusedFor()
    {
        var inUse = false;
        var cond = Waiting.UnusedFor(() => inUse, TimeSpan.FromMilliseconds(20));
        Assert.False(cond()); // the first observation only starts the clock
        await Task.Delay(25);
        Assert.True(cond());
        inUse = true;
        Assert.False(cond()); // in use resets the clock
        inUse = false;
        Assert.False(cond()); // the clock restarted
    }

    [Fact]
    public async Task CameraBusyIsReportedAndStops()
    {
        var sink = new BusySinkFactory();
        var rig = new CameraRig(Preferences.Defaults with { Reconnect = false }, null, CameraRig.StreamFor(-1, null));
        await rig.DisposeAsync();
        await using var cam = new CameraController(rig, sink, rig, CameraRig.TestTiming, Preferences.Defaults with { Reconnect = false },
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CameraController>.Instance);
        cam.RequestStart();
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (cam.Status.State != StreamState.Error && DateTime.UtcNow < deadline) await Task.Delay(2);
        Assert.Equal(Messages.ErrorPrefix + Messages.CameraBusy, cam.Status.Text);
    }

    [Fact]
    public async Task BlurFailureSwitchesBlurOffRaisesNoticeAndKeepsStreaming()
    {
        var notices = new List<string>();
        await using var rig = new CameraRig(
            Preferences.Defaults with { BackgroundBlur = true },
            null,
            () => throw new InvalidOperationException("ONNX session failed"),
            CameraRig.StreamFor(-1, null));
        rig.Camera.BlurFailed += notices.Add;

        rig.Camera.RequestStart();
        await rig.WaitStateAsync(StreamState.Streaming);
        await rig.WaitForAsync(() => !rig.Camera.Current.BackgroundBlur && notices.Count == 1, "blur turned off after error");

        var framesAfter = rig.Sink.Frames;
        await rig.WaitForAsync(() => rig.Sink.Frames > framesAfter + 3, "stream continues after blur error");
        Assert.Equal(StreamState.Streaming, rig.Camera.Status.State);
        Assert.Equal(1, rig.Calls);
        Assert.Equal(1, rig.Sink.Opens);
        Assert.Contains("ONNX session failed", notices[0]);
    }

    [Fact]
    public async Task MovingStreamHandlesBlurTogglesAndRestartsCleanly()
    {
        int segmentCalls = 0;
        int segmentDisposes = 0;
        SourceStep moving = async (output, ct) =>
        {
            var frame = new byte[output.Size.FrameBytes];
            for (int t = 0; !ct.IsCancellationRequested; t++)
            {
                Array.Fill(frame, (byte)(t % 251));
                output.Deliver(frame);
                await Task.Delay(2, ct);
            }
        };

        await using var rig = new CameraRig(
            Preferences.Defaults with { BackgroundBlur = true, BlurStrength = 60 },
            null,
            () => new CountingSegmenter(() => Interlocked.Increment(ref segmentCalls), () => Interlocked.Increment(ref segmentDisposes)),
            moving);

        rig.Camera.RequestStart();
        await rig.WaitStateAsync(StreamState.Streaming);
        await rig.WaitForAsync(() => Volatile.Read(ref segmentCalls) >= 1, "initial segmentation");

        await rig.Camera.UpdateAsync(p => p with { BlurStrength = 90 });
        await rig.Camera.UpdateAsync(p => p with { BackgroundBlur = false });
        await rig.Camera.UpdateAsync(p => p with { BackgroundBlur = true, Lens = "front" });
        await rig.WaitForAsync(() => rig.Calls >= 2 && Volatile.Read(ref segmentDisposes) >= 1, "restarted and disposed prior segmenter");
        await rig.WaitForAsync(() => rig.Sink.Frames > 10, "frames delivered after restart");

        rig.Camera.RequestStop();
        await rig.WaitStateAsync(StreamState.Stopped);
        await rig.WaitForAsync(() => !rig.Camera.Live, "stopped");
    }

    private sealed class CountingSegmenter(Action onPredict, Action onDispose) : Video.IPersonSegmenter
    {
        public void Predict(float[] rgb, float[] foreground)
        {
            onPredict();
            Array.Fill(foreground, 0.5f);
        }
        public void Dispose() => onDispose();
    }

    private sealed class BusySinkFactory : AndroidCamera.Core.Abstractions.IFrameSinkFactory
    {
        public AndroidCamera.Core.Abstractions.IFrameSink Open(FrameSize size) => throw CameraException.Of(CameraError.CameraBusy);
    }
}
