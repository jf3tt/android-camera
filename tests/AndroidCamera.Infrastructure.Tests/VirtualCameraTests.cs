using System.IO.Pipes;
using AndroidCamera.Core;
using AndroidCamera.Core.Abstractions;
using AndroidCamera.Infrastructure.Sinks;

namespace AndroidCamera.Infrastructure.Tests;

public sealed class VirtualCameraTests
{
    private static readonly FrameSize Size = new(1280, 720);

    [Fact]
    public async Task TwoReadersReceiveCompleteFramesAndCanReconnect()
    {
        using var publisher = new FramePublisher(Size);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var frame = new byte[Size.FrameBytes];
        for (int i = 2; i < frame.Length; i += 3) frame[i] = 255;
        publisher.Send(frame);
        using var first = await Connect(publisher, timeout.Token);
        using var second = await Connect(publisher, timeout.Token);
        async Task CheckRed(Stream client)
        {
            var sample = new byte[Size.Width * Size.Height * 3 / 2];
            await client.ReadExactlyAsync(sample, timeout.Token);
            Assert.Equal(82, sample[0]);
            Assert.Equal(82, sample[Size.Width * Size.Height - 1]);
            Assert.Equal(90, sample[^2]);
            Assert.Equal(240, sample[^1]);
        }
        await Task.WhenAll(CheckRed(first), CheckRed(second));
        Assert.True(publisher.IsConnected);
        first.Dispose();
        using var third = await Connect(publisher, timeout.Token);
        await CheckRed(third);
    }

    [Fact]
    public async Task StopWhileReaderIsStalledAndRestart()
    {
        for (var cycle = 0; cycle < 2; cycle++)
        {
            using var publisher = new FramePublisher(Size);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var client = await Connect(publisher, timeout.Token);
            var prefix = new byte[32];
            await client.ReadExactlyAsync(prefix, timeout.Token);
            Assert.All(prefix, value => Assert.Equal(16, value));
            await Task.Run(publisher.Dispose).WaitAsync(timeout.Token);
            Assert.False(publisher.IsConnected);
        }
    }

    /// <summary>
    /// Regression for "the picture in Google Meet freezes after a stream setting changes": a restart used to close the virtual
    /// camera (CameraClose and the frame pipe), so the Frame Server source of an application that had the camera open read a
    /// broken pipe and stopped. Now the reader stays connected through the restart and keeps getting frames.
    /// </summary>
    [Fact]
    public async Task AReaderKeepsReceivingFramesWhileTheStreamRestarts()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var factory = new PublisherFactory();
        await using var camera = new CameraController(new PacedSource(), factory, new NoSave(), CameraTiming.Default,
            Preferences.Defaults with { Reconnect = false }, Microsoft.Extensions.Logging.Abstractions.NullLogger<CameraController>.Instance);
        camera.RequestStart();
        while (camera.Status.State != StreamState.Streaming) await Task.Delay(10, timeout.Token);
        var publisher = factory.Opened.Single();
        using var reader = await Connect(publisher, timeout.Token);
        var frame = new byte[Size.Width * Size.Height * 3 / 2];
        await reader.ReadExactlyAsync(frame, timeout.Token);

        await camera.UpdateAsync(p => p with { FPS = "24", Rate = 6 }); // restarts the phone stream
        await camera.UpdateAsync(p => p with { WhiteBalance = WhiteBalanceChoice.Lock }); // this source is not live: restarts as well
        var frames = 0;
        var until = DateTime.UtcNow.AddSeconds(1.5);
        while (DateTime.UtcNow < until)
        {
            await reader.ReadExactlyAsync(frame, timeout.Token); // a closed camera ends the pipe: EndOfStreamException
            frames++;
        }
        while (camera.Status.State != StreamState.Streaming) await Task.Delay(10, timeout.Token);
        Assert.True(frames >= 30, $"frames during the restarts: {frames}");
        Assert.True(factory.Opened.Count == 1, "the virtual camera was recreated");
        Assert.True(publisher.IsConnected);
        Assert.Equal(StreamState.Streaming, camera.Status.State);
    }

    private sealed class PublisherFactory : IFrameSinkFactory
    {
        public List<FramePublisher> Opened { get; } = [];

        public IFrameSink Open(FrameSize size)
        {
            var p = new FramePublisher(size);
            lock (Opened) Opened.Add(p);
            return p;
        }
    }

    private sealed class PacedSource : IFrameSource
    {
        public async Task RunAsync(Preferences preferences, FrameOutput output, CancellationToken ct)
        {
            await Task.Delay(300, ct); // like starting the scrcpy server
            var frame = new byte[output.Size.FrameBytes];
            while (true)
            {
                output.Deliver(frame);
                await Task.Delay(33, ct);
            }
        }
    }

    private sealed class NoSave : IPreferencesPersistence
    {
        public void Persist(Preferences old, Preferences next) { }
    }

    [Fact]
    public void RejectsInvalidFrameBeforePublishing()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FramePublisher(new(1, 1)));
        using var publisher = new FramePublisher(Size);
        Assert.Throws<ArgumentException>(() => publisher.Send(new byte[3]));
    }

    private static async Task<NamedPipeClientStream> Connect(FramePublisher publisher, CancellationToken token)
    {
        var pipe = new NamedPipeClientStream(".", publisher.PipeName, PipeDirection.In, PipeOptions.Asynchronous);
        try { await pipe.ConnectAsync(token); return pipe; }
        catch { pipe.Dispose(); throw; }
    }
}
