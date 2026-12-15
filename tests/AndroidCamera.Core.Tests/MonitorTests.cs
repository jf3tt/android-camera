using AndroidCamera.Core;

namespace AndroidCamera.Core.Tests;

public class MonitorTests
{
    [Fact]
    public void RateMeterNeverNegativeAcrossReconnect()
    {
        var m = new RateMeter();
        var t0 = DateTimeOffset.FromUnixTimeSeconds(1000);
        long Ns(DateTimeOffset t) => (t - DateTimeOffset.UnixEpoch).Ticks * 100;
        var since = Ns(t0);
        Assert.Null(m.Sample(t0, since, 0, 0)); // no rate before one second has passed
        var s = m.Sample(t0.AddSeconds(1), since, 30, 1_000_000);
        Assert.NotNull(s);
        Assert.Equal(30, s.Fps);
        Assert.Equal(8000, s.Kbps);
        Assert.Equal(1, s.Uptime);
        // Reconnect: not streaming for a while, counters keep growing.
        Assert.Null(m.Sample(t0.AddSeconds(2), 0, 40, 1_200_000));
        var since2 = Ns(t0.AddMilliseconds(2500));
        m.Sample(t0.AddMilliseconds(2600), since2, 45, 1_300_000);
        s = m.Sample(t0.AddSeconds(3), since2, 55, 1_400_000);
        Assert.NotNull(s);
        Assert.True(s.Fps >= 0 && s.Kbps >= 0);
    }

    [Fact]
    public async Task MonitorSendsChangesOnly()
    {
        await using var r = new CameraRig(Preferences.Defaults, null, CameraRig.StreamFor(-1, null));
        var m = new CameraMonitor();
        var now = DateTimeOffset.UtcNow;

        var (first, sent) = m.Next(now, r.Camera, null, null, true);
        Assert.NotNull(first.Settings);
        Assert.Null(first.Picture);
        Assert.False(sent);
        Assert.Equal(StreamState.Stopped, first.State);
        Assert.Null(m.Next(now, r.Camera, null, null, true).State.Settings); // settings resent without a change

        r.Camera.RequestStart();
        await r.WaitForAsync(() => r.Camera.Preview != null, "preview");
        var (denied, sentDenied) = m.Next(now, r.Camera, null, null, false);
        Assert.Null(denied.Picture); // picture sent although not allowed
        Assert.False(sentDenied);
        var (pic, sentPic) = m.Next(now, r.Camera, null, null, true);
        Assert.NotNull(pic.Picture?.Image);
        Assert.True(sentPic);

        r.Camera.RequestStop();
        await r.WaitStateAsync(StreamState.Stopped);
        var (cleared, sentCleared) = m.Next(now, r.Camera, null, null, false);
        // a cleared preview must be reported even when pictures are not allowed
        Assert.NotNull(cleared.Picture);
        Assert.Null(cleared.Picture.Image);
        Assert.False(sentCleared);

        var cams = new CameraList([], Loading: true);
        Assert.Same(cams, m.Next(now, r.Camera, null, cams, true).State.Cameras);
        Assert.Null(m.Next(now, r.Camera, null, cams, true).State.Cameras); // camera list resent
    }
}
