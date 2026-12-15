using AndroidCamera.Core.Video;
using Microsoft.Extensions.Logging.Abstractions;

namespace AndroidCamera.Core.Tests;

public class BackgroundBlurTests
{
    [Fact]
    public void MixedMaskPreservesForegroundAndBlendsTheBackground()
    {
        var size = new FrameSize(4, 1);
        byte[] frame = [0, 10, 20, 20, 30, 40, 80, 90, 100, 100, 110, 120];
        var result = new BlurCompositor(size).Apply(frame, [255, 0, 128, 255], 50);
        Assert.Equal(new byte[] { 0, 10, 20, 50, 60, 70, 65, 75, 85, 100, 110, 120 }, result);
    }

    [Fact]
    public void MaskUpsamplingInterpolatesAndClampsAtImageEdges()
    {
        var dest = new byte[16];
        new BilinearScale(2, 2, 4, 4).Resize([0, 100, 100, 200], dest, 1);
        Assert.Equal(new byte[] { 0, 25, 75, 100, 25, 50, 100, 125, 75, 100, 150, 175, 100, 125, 175, 200 }, dest);
    }

    [Fact]
    public void ModelReceivesNormalizedRgbPlanes()
    {
        const int plane = BackgroundBlur.MaskWidth * BackgroundBlur.MaskHeight;
        var rgb = new float[3 * plane];
        BackgroundBlur.PackRgb([0, 128, 255], new(1, 1), rgb);
        Assert.Equal(1f, rgb[0]);
        Assert.Equal(128 / 255f, rgb[plane]);
        Assert.Equal(0f, rgb[2 * plane]);
    }

    [Fact]
    public async Task SlowInferenceDoesNotBlockDeliveryOrQueueOlderFrames()
    {
        using var release = new ManualResetEventSlim();
        var model = new DelayedSegmenter(release);
        await using var blur = new BackgroundBlur(new(4, 1), () => model, NullLogger.Instance);
        var on = Preferences.Defaults with { BackgroundBlur = true };
        byte[] frame = [0, 0, 0, 0, 0, 0, 100, 100, 100, 100, 100, 100];
        try
        {
            for (int i = 0; i < 5; i++) Assert.Equal(frame, blur.Process(frame, on).ToArray());
            await model.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(frame, blur.Process(frame, Preferences.Defaults).ToArray());
            Assert.Equal(1, model.Calls);
        }
        finally { release.Set(); }
        var limit = DateTime.UtcNow.AddSeconds(5);
        while (blur.Process(frame, on)[0] != 50)
        {
            Assert.True(DateTime.UtcNow < limit, "Expected a fresh background mask");
            await Task.Delay(5);
        }
        Assert.Equal(frame, blur.Process(frame, Preferences.Defaults).ToArray());
    }

    private sealed class DelayedSegmenter(ManualResetEventSlim release) : IPersonSegmenter
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public void Predict(float[] rgb, float[] foreground)
        {
            Interlocked.Increment(ref Calls);
            Started.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(5));
            Array.Clear(foreground);
        }
        public void Dispose() { }
    }
}
