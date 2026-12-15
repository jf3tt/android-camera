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

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 5)]
    [InlineData(17, 13)]
    [InlineData(127, 71)]
    [InlineData(256, 144)]
    [InlineData(320, 240)]
    [InlineData(720, 1280)]
    [InlineData(1280, 720)]
    [InlineData(1920, 1080)]
    public void FuzzSizesAndStrengthsProduceValidFrames(int width, int height)
    {
        var size = new FrameSize(width, height);
        var frame = new byte[size.FrameBytes];
        var mask = new byte[width * height];
        var rng = new Random(width * 397 ^ height);
        rng.NextBytes(frame);
        rng.NextBytes(mask);

        var rgb = new float[3 * BackgroundBlur.MaskWidth * BackgroundBlur.MaskHeight];
        BackgroundBlur.PackRgb(frame, size, rgb);
        Assert.All(rgb, v => Assert.InRange(v, 0f, 1f));

        var compositor = new BlurCompositor(size);
        foreach (int strength in new[] { -50, 0, 1, 25, 50, 100, 500 })
        {
            var output = compositor.Apply(frame, mask, strength);
            Assert.Equal(size.FrameBytes, output.Length);
        }
    }

    [Fact]
    public void InvalidSizesFramesAndMasksAreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BlurCompositor(new(0, 10)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BlurCompositor(new(10, -1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BilinearScale(0, 2, 4, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BilinearScale(2, 2, 4, 4).Resize(new byte[4], new byte[16], 4));

        var compositor = new BlurCompositor(new(4, 2));
        Assert.Throws<ArgumentException>(() => compositor.Apply([], new byte[8], 50));
        Assert.Throws<ArgumentException>(() => compositor.Apply(new byte[24], [], 50));
        Assert.Throws<ArgumentException>(() => compositor.Apply(new byte[24], new byte[9], 50));
    }

    [Fact]
    public async Task NonFiniteModelOutputsClampSafely()
    {
        var model = new DelegateSegmenter((_, fg) =>
        {
            fg[0] = float.NaN;
            fg[1] = float.PositiveInfinity;
            fg[2] = float.NegativeInfinity;
            fg[3] = -5f;
            fg[4] = 10f;
            for (int i = 5; i < fg.Length; i++) fg[i] = 0.5f;
        });
        await using var blur = new BackgroundBlur(new(8, 4), () => model, NullLogger.Instance);
        var on = Preferences.Defaults with { BackgroundBlur = true };
        var frame = Enumerable.Range(0, 8 * 4 * 3).Select(i => (byte)(i % 256)).ToArray();

        var limit = DateTime.UtcNow.AddSeconds(5);
        byte[] result = [];
        while (DateTime.UtcNow < limit)
        {
            result = blur.Process(frame, on).ToArray();
            if (!result.SequenceEqual(frame)) break;
            await Task.Delay(5);
        }
        Assert.Equal(frame.Length, result.Length);
        Assert.False(result.SequenceEqual(frame));
    }

    [Fact]
    public async Task ModelLoadFailureInvokesCallbackOnceAndReturnsOriginalFrame()
    {
        var errors = new List<string>();
        await using var blur = new BackgroundBlur(
            new(4, 2),
            () => throw new FileNotFoundException("landscape.onnx missing"),
            NullLogger.Instance,
            errors.Add);
        var on = Preferences.Defaults with { BackgroundBlur = true };
        var frame = new byte[4 * 2 * 3];
        Array.Fill(frame, (byte)77);

        var limit = DateTime.UtcNow.AddSeconds(5);
        while (errors.Count == 0 && DateTime.UtcNow < limit)
        {
            Assert.Equal(frame, blur.Process(frame, on).ToArray());
            await Task.Delay(5);
        }
        // Further frames keep passing through without spamming errors.
        for (int i = 0; i < 5; i++) Assert.Equal(frame, blur.Process(frame, on).ToArray());
        Assert.Single(errors);
        Assert.Contains("landscape.onnx missing", errors[0]);
    }

    [Fact]
    public async Task FrameSizeMismatchFailsSafeWithoutThrowing()
    {
        var errors = new List<string>();
        await using var blur = new BackgroundBlur(new(8, 4), () => new DelegateSegmenter((_, _) => { }), NullLogger.Instance, errors.Add);
        var on = Preferences.Defaults with { BackgroundBlur = true };
        byte[] shortFrame = [1, 2, 3, 4, 5, 6];

        Assert.Equal(shortFrame, blur.Process(shortFrame, on).ToArray());
        Assert.Single(errors);
        Assert.Contains("Frame size mismatch", errors[0]);
    }

    [Fact]
    public async Task DisposeWaitsForInFlightInferenceAndBlocksFurtherProcessing()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int disposedDuringPredict = 0;
        int disposeCount = 0;
        int predictCount = 0;

        var model = new DelegateSegmenter(
            (_, fg) =>
            {
                Interlocked.Increment(ref predictCount);
                started.Set();
                release.Wait(TimeSpan.FromSeconds(5));
                if (Volatile.Read(ref disposeCount) > 0) Interlocked.Increment(ref disposedDuringPredict);
                Array.Clear(fg);
            },
            () => Interlocked.Increment(ref disposeCount));

        var blur = new BackgroundBlur(new(4, 2), () => model, NullLogger.Instance);
        var on = Preferences.Defaults with { BackgroundBlur = true };
        var frame = new byte[4 * 2 * 3];
        blur.Process(frame, on);
        Assert.True(started.Wait(TimeSpan.FromSeconds(5)));

        var disposeTask = blur.DisposeAsync().AsTask();
        await Task.Delay(30);
        Assert.False(disposeTask.IsCompleted);
        Assert.Equal(0, Volatile.Read(ref disposeCount));

        release.Set();
        await disposeTask;
        Assert.Equal(0, Volatile.Read(ref disposedDuringPredict));
        Assert.Equal(1, Volatile.Read(ref disposeCount));

        // Double dispose and post-dispose Process are safe no-ops.
        await blur.DisposeAsync();
        Assert.Equal(1, Volatile.Read(ref disposeCount));
        Assert.Equal(frame, blur.Process(frame, on).ToArray());
        Assert.Equal(1, Volatile.Read(ref predictCount));
    }

    private sealed class DelegateSegmenter(Action<float[], float[]> predict, Action? onDispose = null) : IPersonSegmenter
    {
        public void Predict(float[] rgb, float[] foreground) => predict(rgb, foreground);
        public void Dispose() => onDispose?.Invoke();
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
