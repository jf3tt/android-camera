using System.IO.Pipes;
using AndroidCamera.Core;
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
