using System.Drawing;
using AndroidCamera.Core.Video;

namespace AndroidCamera.Core.Tests;

public class ImageStabilizationTests
{
    private static readonly Preferences On = Preferences.Defaults with { ImageStabilization = true };

    [Theory]
    [InlineData(5, -3)]
    [InlineData(-6, 7)]
    [InlineData(0, 0)]
    public void FindsBackgroundShiftWithIndependentForegroundMotion(int dx, int dy)
    {
        // The subject moves independently, obscuring the centre and some of the perimeter tiles.
        var before = MotionSample(0, 0, 30, 22);
        var after = MotionSample(dx, dy, 54, 16);
        var shift = GlobalMotion.Estimate(before, after);
        Assert.InRange(shift.X, dx - 0.2, dx + 0.2);
        Assert.InRange(shift.Y, dy - 0.2, dy + 0.2);
    }

    [Fact]
    public void RejectsFlatRepetitiveAndForegroundOnlyMatches()
    {
        var before = new byte[GlobalMotion.Width * GlobalMotion.Height];
        var after = MotionSample(0, 0, 44, 22);
        for (int i = 0; i < after.Length; i++)
        {
            // A striped background cannot determine horizontal displacement; the only texture is in the centre.
            before[i] = (byte)(i % 4 * 50);
            int x = i % GlobalMotion.Width, y = i / GlobalMotion.Width;
            if (x < 44 || x >= 116 || y < 22 || y >= 74) after[i] = before[i];
        }
        Assert.Equal(default, GlobalMotion.Estimate(before, after));
        Array.Clear(before);
        Assert.Equal(default, GlobalMotion.Estimate(before, before));
    }

    private static byte[] MotionSample(int dx, int dy, int subjectX, int subjectY)
    {
        var random = new Random(47);
        var texture = new byte[(GlobalMotion.Width + 20) * (GlobalMotion.Height + 20)];
        random.NextBytes(texture);
        var sample = new byte[GlobalMotion.Width * GlobalMotion.Height];
        for (int y = 0; y < GlobalMotion.Height; y++)
        for (int x = 0; x < GlobalMotion.Width; x++)
        {
            bool foreground = x >= subjectX && x < subjectX + 72 && y >= subjectY && y < subjectY + 52;
            int sourceX = foreground ? x - subjectX + 10 : x - dx + 10;
            int sourceY = foreground ? GlobalMotion.Height + 9 - (y - subjectY) : y - dy + 10;
            sample[y * GlobalMotion.Width + x] = texture[sourceY * (GlobalMotion.Width + 20) + sourceX];
        }
        return sample;
    }

    [Fact]
    public void CancelsAQuickReversalAndRecentersAfterATap()
    {
        var filter = new StabilizationFilter();
        double seconds = 1.0 / 30;
        for (int i = 0; i < 30; i++) filter.Step(new FrameShift(0.08, -0.07), seconds);
        Assert.Equal(default, filter.Offset);

        filter.Step(new FrameShift(3, -2), seconds);
        Assert.Equal(new FrameShift(3, -2), filter.Offset);
        filter.Step(new FrameShift(-3, 2), seconds);
        Assert.InRange(filter.Offset.X, -0.2, 0);
        Assert.InRange(filter.Offset.Y, 0, 0.13);

        filter.Step(new FrameShift(4, -3), seconds);
        for (int i = 0; i < 120; i++)
        {
            var last = filter.Offset;
            filter.Step(default, seconds);
            Assert.InRange(filter.Offset.X, 0, last.X);
            Assert.InRange(filter.Offset.Y, last.Y, 0);
        }
        Assert.InRange(filter.Offset.X, 0, 0.003);
        Assert.InRange(filter.Offset.Y, -0.003, 0);
        filter.Reset();
        Assert.Equal(default, filter.Offset);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void ClampsEvenRepeatedMotionInsideTheComposedCropAndPreservesBars(int direction)
    {
        var size = new FrameSize(320, 180);
        var content = new CropRect(0, 30, 320, 120);
        var framing = new CropRect(16, 9, 288, 162);
        var filter = new StabilizationFilter();
        for (int i = 0; i < 100; i++) filter.Step(new FrameShift(8 * direction, -8 * direction), 1.0 / 30);
        Assert.Equal(direction * ImageStabilizer.Margin * GlobalMotion.Width, filter.Offset.X);
        Assert.Equal(-direction * ImageStabilizer.Margin * GlobalMotion.Height, filter.Offset.Y);

        var (source, destination) = ImageStabilizer.Compose(size, framing, content, filter.Offset);
        Assert.Equal(new Rectangle(0, 23, 320, 134), destination);
        Assert.InRange(source.X, framing.X, framing.CenterX);
        Assert.InRange(source.Right, framing.CenterX, framing.Right);
        Assert.InRange(source.Y, content.Y, content.CenterY);
        Assert.InRange(source.Bottom, content.CenterY, content.Bottom);
        Assert.Equal((1 - 2 * ImageStabilizer.Margin) * framing.Width, source.Width, 8);

        var frame = new byte[size.FrameBytes];
        frame.AsSpan(30 * 320 * 3, 120 * 320 * 3).Fill(200);
        var scaled = new CropScaler(size).Apply(frame, source, destination);
        Assert.All(scaled.AsSpan(0, 23 * 320 * 3).ToArray(), b => Assert.Equal(0, b));
        Assert.All(scaled.AsSpan(23 * 320 * 3, 134 * 320 * 3).ToArray(), b => Assert.Equal(200, b));
        Assert.All(scaled.AsSpan(157 * 320 * 3).ToArray(), b => Assert.Equal(0, b));
    }

    [Fact]
    public void SettingDefaultsOffAndSurvivesRoundTripWithoutChangingTheStreamPart()
    {
        Assert.False(Preferences.Defaults.ImageStabilization);
        Assert.False(System.Text.Json.JsonSerializer.Deserialize<Preferences>("{}")!.ImageStabilization);
        Assert.True(System.Text.Json.JsonSerializer.Deserialize<Preferences>(System.Text.Json.JsonSerializer.Serialize(On))!.ImageStabilization);
        Assert.Equal(Preferences.Defaults.StreamPart, On.StreamPart);
        Assert.True(Preferences.Defaults.SameStreamExceptPanel(On));
    }

    [Fact]
    public async Task TogglingStabilizationKeepsTheSourceAndVirtualCameraOpen()
    {
        await using var rig = new CameraRig(Preferences.Defaults, null, CameraRig.StreamFor(-1, null));
        rig.Camera.RequestStart();
        await rig.WaitStateAsync(StreamState.Streaming);
        foreach (var settings in new[] { On, Preferences.Defaults })
        {
            await rig.Camera.ApplyAsync(settings);
            long frames = rig.Sink.Frames;
            await rig.WaitForAsync(() => rig.Sink.Frames > frames + 2, "more frames after toggling stabilization");
            Assert.Equal(settings.ImageStabilization, rig.Camera.Current.ImageStabilization);
        }
        Assert.Equal(1, rig.Calls);
        Assert.Equal(1, rig.Sink.Opens);
        Assert.Equal(0, rig.Sink.Closed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ErrorDisablesStabilizationOnceAndKeepsDeliveringFrames(bool persistenceFails)
    {
        var notice = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int notices = 0;
        await using var rig = new CameraRig(On, null, async (output, ct) =>
        {
            var frame = new byte[output.Size.FrameBytes];
            output.Deliver(frame);
            // Inject a failure at the crop stage only. The source continues delivering valid frames.
            for (int i = 0; i < 3; i++) Assert.Equal(1, output.CropFrame(new byte[1], On).Length);
            await CameraRig.StreamFor(-1, null)(output, ct);
        });
        if (persistenceFails) rig.PersistError = new IOException("Preferences unavailable");
        rig.Camera.StabilizationFailed += reason =>
        {
            Interlocked.Increment(ref notices);
            notice.TrySetResult(reason);
        };

        rig.Camera.RequestStart();
        Assert.Contains("smaller than the output size", await notice.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await rig.WaitForAsync(() => !rig.Camera.Current.ImageStabilization, "stabilization disabled after failure");
        long frames = rig.Sink.Frames;
        await rig.WaitForAsync(() => rig.Sink.Frames > frames + 2, "more frames after stabilization fails");
        Assert.False(Assert.Single(rig.Saved).ImageStabilization);
        Assert.Equal(1, notices);
        Assert.Equal(1, rig.Calls);
        Assert.Equal(1, rig.Sink.Opens);
        Assert.Equal(StreamState.Streaming, rig.Camera.Status.State);
    }
}
