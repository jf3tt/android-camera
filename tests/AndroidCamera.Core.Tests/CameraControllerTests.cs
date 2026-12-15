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

    private sealed class BusySinkFactory : AndroidCamera.Core.Abstractions.IFrameSinkFactory
    {
        public AndroidCamera.Core.Abstractions.IFrameSink Open(FrameSize size) => throw CameraException.Of(CameraError.CameraBusy);
    }
}
