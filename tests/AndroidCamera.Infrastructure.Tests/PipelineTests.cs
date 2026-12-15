using AndroidCamera.Core;
using AndroidCamera.Core.Abstractions;
using AndroidCamera.Infrastructure.Decoding;
using AndroidCamera.Infrastructure.Processes;
using AndroidCamera.Infrastructure.Sinks;
using Microsoft.Extensions.Logging.Abstractions;

namespace AndroidCamera.Infrastructure.Tests;

/// <summary>End-to-end pieces that need ffmpeg and the virtual camera DLL; they return early where those are unavailable.</summary>
public class PipelineTests
{
    private static string? FindFFmpeg()
    {
        try { return new FFmpegLocator(null).Find(); } catch (CameraException) { return null; }
    }

    private sealed class DecodingSource(FFmpegDecoder decoder, Stream h264) : IFrameSource
    {
        public Task RunAsync(Preferences p, FrameOutput output, CancellationToken ct) =>
            decoder.DecodeAsync(new DecoderInput(DecoderInputKind.H264Stream, h264), p, output.Size, output, CameraError.AndroidStream, ct);
    }

    private sealed class CountingSink : IFrameSink, IFrameSinkFactory
    {
        public int Frames;
        public byte[]? Last;
        public void Send(ReadOnlySpan<byte> frame) { Interlocked.Increment(ref Frames); Last = frame.ToArray(); }
        public bool IsConnected => false;
        public void Dispose() { }
        public IFrameSink Open(FrameSize size) => this;
    }

    [Fact]
    public async Task FFmpegDecodesH264ToLetterboxedBgrFrames()
    {
        var ffmpeg = FindFFmpeg();
        if (ffmpeg is null) return;
        // A 640x480 (4:3) test pattern must come out letterboxed inside 1280x720.
        var tmp = Path.Combine(Path.GetTempPath(), "ac-" + Guid.NewGuid().ToString("N")[..8] + ".h264");
        try
        {
            var gen = await ProcessRunner.RunAsync(ffmpeg, ["-v", "error", "-y", "-f", "lavfi", "-i", "testsrc=size=640x480:rate=30", "-t", "2", "-f", "h264", tmp], CancellationToken.None);
            Assert.Equal(0, gen.ExitCode);
            var sink = new CountingSink();
            var decoder = new FFmpegDecoder(new FFmpegLocator(null), NullLogger<FFmpegDecoder>.Instance);
            using var file = File.OpenRead(tmp);
            await using var camera = new CameraController(new DecodingSource(decoder, file), sink, new NoPersistence(),
                CameraTiming.Default, Preferences.Defaults with { Reconnect = false }, NullLogger<CameraController>.Instance);
            camera.RequestStart();
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (sink.Frames < 20 && DateTime.UtcNow < deadline) await Task.Delay(20);
            Assert.True(sink.Frames >= 20, $"frames: {sink.Frames}, status: {camera.Status}");
            Assert.NotNull(camera.Preview);
            Assert.Equal(1280 * 720 * 3, sink.Last!.Length);
            // pad: the first pixel (top-left) is black bars, the centre is picture.
            Assert.Equal(0, sink.Last[0]);
            var centre = 3 * (360 * 1280 + 640);
            Assert.NotEqual(0, sink.Last[centre] + sink.Last[centre + 1] + sink.Last[centre + 2]);
        }
        finally
        {
            File.Delete(tmp);
        }
    }

    private sealed class NoPersistence : IPreferencesPersistence { public void Persist(Preferences old, Preferences next) { } }

    [Fact]
    public async Task BrokenInputReportsTheFailureKindWithFFmpegsLastLine()
    {
        var ffmpeg = FindFFmpeg();
        if (ffmpeg is null) return;
        var decoder = new FFmpegDecoder(new FFmpegLocator(null), NullLogger<FFmpegDecoder>.Instance);
        var sink = new CountingSink();
        await using var camera = new CameraController(new DecodingSource(decoder, new MemoryStream(new byte[2000])), sink, new NoPersistence(),
            CameraTiming.Default, Preferences.Defaults with { Reconnect = false }, NullLogger<CameraController>.Instance);
        camera.RequestStart();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (camera.Status.State != StreamState.Error && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.Equal(StreamState.Error, camera.Status.State);
        Assert.StartsWith(Messages.ErrorPrefix + Messages.AndroidStream, camera.Status.Text);
    }

    [Fact]
    public void SoftcamFilterOpensSendsAndCloses()
    {
        using var dir = new TempDir();
        var root = @"Software\AndroidCameraTests\" + Guid.NewGuid().ToString("N");
        try
        {
            var dll = new FilterRegistration(FilterBytes, root).Install(dir);
            var factory = new SoftcamSinkFactory(() => dll);
            IFrameSink sink;
            try { sink = factory.Open(new FrameSize(1280, 720)); }
            catch (CameraException e) when (e.Kind == CameraError.CameraBusy) { return; } // the app itself is running
            using (sink)
            {
                Assert.False(sink.IsConnected);
                sink.Send(new byte[1280 * 720 * 3]);
            }
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\AndroidCameraTests", throwOnMissingSubKey: false);
        }
    }

    private static byte[] FilterBytes()
    {
        using var s = typeof(FilterRegistration).Assembly.GetManifestResourceStream("AndroidUSB.dll")!;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}
