using System.Buffers.Binary;
using AndroidCamera.Core;
using AndroidCamera.Core.Abstractions;
using AndroidCamera.Core.Video;
using AndroidCamera.Infrastructure.Decoding;
using AndroidCamera.Infrastructure.MediaFoundation;
using AndroidCamera.Infrastructure.Processes;
using Microsoft.Extensions.Logging.Abstractions;

namespace AndroidCamera.Infrastructure.Tests;

/// <summary>
/// Decodes a short real H.264 clip (made by ffmpeg when it is available) through Media Foundation. They return early where
/// Media Foundation or ffmpeg is missing, as on CI.
/// </summary>
public class MediaFoundationTests
{
    private static string? FindFFmpeg()
    {
        try { return new FFmpegLocator(null).Find(); } catch (CameraException) { return null; }
    }

    /// <summary>Access units (Annex B) of a 1280x720 30 fps clip: baseline, no B-frames, an access unit delimiter before each picture.</summary>
    private static async Task<List<byte[]>?> MakeClipAsync(int seconds = 2, string size = "1280x720")
    {
        var ffmpeg = FindFFmpeg();
        if (ffmpeg is null) return null;
        var file = Path.Combine(Path.GetTempPath(), "ac-mf-" + Guid.NewGuid().ToString("N")[..8] + ".h264");
        try
        {
            var r = await ProcessRunner.RunAsync(ffmpeg, ["-v", "error", "-y", "-f", "lavfi", "-i", $"testsrc=size={size}:rate=30", "-t", seconds.ToString(),
                "-c:v", "libx264", "-profile:v", "baseline", "-bf", "0", "-g", "30", "-x264-params", "aud=1", "-pix_fmt", "yuv420p", "-f", "h264", file], CancellationToken.None);
            Assert.Equal(0, r.ExitCode);
            var data = File.ReadAllBytes(file);
            var units = new List<byte[]>();
            var nals = H264.SplitNals(data);
            var starts = nals.Where(n => H264.NalType(data[n.Offset]) == H264.NalAud).Select(n => n.Offset - 3).ToList();
            for (var i = 0; i < starts.Count; i++)
            {
                var begin = Math.Max(0, starts[i] - (starts[i] > 0 && data[starts[i] - 1] == 0 ? 1 : 0));
                var end = i + 1 < starts.Count ? starts[i + 1] - (data[starts[i + 1] - 1] == 0 ? 1 : 0) : data.Length;
                units.Add(data[begin..end]);
            }
            return units;
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static byte[] Config(byte[] firstUnit)
    {
        var nals = H264.SplitNals(firstUnit);
        var parts = nals.Where(n => H264.NalType(firstUnit[n.Offset]) is H264.NalSps or H264.NalPps)
            .SelectMany(n => new byte[] { 0, 0, 0, 1 }.Concat(firstUnit.AsSpan(n.Offset, n.Length).ToArray()));
        return parts.ToArray();
    }

    private static List<byte[]> ScrcpyStream(List<byte[]> units, int w, int h)
    {
        var chunks = new List<byte[]>();
        void Write(byte[] b) => chunks.Add(b);
        var codec = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(codec, ScrcpyPacketSource.H264Codec);
        Write(codec);
        var session = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(session, 0x80000000);
        BinaryPrimitives.WriteUInt32BigEndian(session.AsSpan(4), (uint)w);
        BinaryPrimitives.WriteUInt32BigEndian(session.AsSpan(8), (uint)h);
        Write(session);
        void Packet(byte[] payload, long pts, bool config, bool key)
        {
            var head = new byte[12];
            BinaryPrimitives.WriteUInt64BigEndian(head, (ulong)pts | (config ? 1UL << 62 : 0) | (key ? 1UL << 61 : 0));
            BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(8), (uint)payload.Length);
            Write([.. head, .. payload]);
        }
        Packet(Config(units[0]), 0, config: true, key: false);
        for (var i = 0; i < units.Count; i++) Packet(units[i], i * 33_333L, config: false, key: H264.ContainsIdr(units[i]));
        return chunks;
    }

    /// <summary>Delivers a packet at a time, a few milliseconds apart, like a live stream (a burst would be dropped as "late").</summary>
    private sealed class PacedStream(IEnumerable<byte[]> chunks, int delayMs = 6) : Stream
    {
        private readonly Queue<byte[]> _chunks = new(chunks);
        private byte[] _current = [];
        private int _offset;
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_offset >= _current.Length)
            {
                if (_chunks.Count == 0) return 0;
                await Task.Delay(delayMs, ct);
                _current = _chunks.Dequeue();
                _offset = 0;
            }
            var n = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsMemory(_offset, n).CopyTo(buffer);
            _offset += n;
            return n;
        }
    }

    private sealed class RecordingSink : IFrameSink, IFrameSinkFactory
    {
        public readonly List<byte[]> Frames = [];
        public void Send(ReadOnlySpan<byte> frame) { lock (Frames) Frames.Add(frame.ToArray()); }
        public bool IsConnected => false;
        public void Dispose() { }
        public IFrameSink Open(FrameSize size) => this;
        public int Count { get { lock (Frames) return Frames.Count; } }
    }

    private sealed class DecodingSource(IVideoDecoder decoder, Stream stream) : IFrameSource
    {
        public Task RunAsync(Preferences p, FrameOutput output, CancellationToken ct) =>
            decoder.DecodeAsync(new DecoderInput(DecoderInputKind.ScrcpyVideo, stream), p, output.Size, output, CameraError.AndroidStream, ct);
    }

    private sealed class NoPersistence : IPreferencesPersistence { public void Persist(Preferences old, Preferences next) { } }

    private static double Mean(byte[] frame) => frame.Average(b => (double)b);

    private sealed class MediaFoundationFactAttribute : FactAttribute
    {
        public MediaFoundationFactAttribute()
        {
            if (!new MediaFoundationDecoder(NullLogger<MediaFoundationDecoder>.Instance).IsSupported)
                Skip = "The Media Foundation H.264 decoder is unavailable.";
        }
    }

    [MediaFoundationFact]
    public void SoftwareMftDecodesAnnexBWithoutAnExternalExecutable()
    {
        // One 64x48 solid-red IDR picture encoded with libx264 baseline, including its SPS and PPS.
        byte[] picture = Convert.FromHexString(
            "000000010910000000016742C00AD9047B0110000003001000000303C0F1226480" +
            "0000000168CB83CB200000016588840BF118A00024731C0004436380009AD49C9C9D75D75D75D75E");
        var size = new FrameSize(64, 48);
        using var session = DecoderSession.Create(64, 48, size, NullLogger.Instance, hardware: false);
        var frame = new byte[size.FrameBytes];
        int count = 0;
        for (int i = 0; i < 10; i++)
            session.Decode(picture, i * 33_333L, PictureSettings.From(Preferences.Defaults), frame, false, bgr =>
            {
                Assert.InRange(bgr[0], 0, 30);
                Assert.InRange(bgr[1], 0, 30);
                Assert.InRange(bgr[2], 220, 255);
                count++;
            });
        Assert.True(count >= 8, $"Decoded {count} pictures.");
    }

    [Fact]
    public async Task DecodesARealClipThroughTheWholePipeline()
    {
        var decoder = new MediaFoundationDecoder(NullLogger<MediaFoundationDecoder>.Instance);
        if (!decoder.IsSupported) return;
        var units = await MakeClipAsync();
        if (units is null) return;

        var sink = new RecordingSink();
        await using var camera = new CameraController(new DecodingSource(decoder, new PacedStream(ScrcpyStream(units, 1280, 720))), sink, new NoPersistence(),
            CameraTiming.Default, Preferences.Defaults with { Reconnect = false }, NullLogger<CameraController>.Instance);
        camera.RequestStart();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (camera.Status.State != StreamState.Error && DateTime.UtcNow < deadline) await Task.Delay(20);

        // The clip ends, which the controller reports as a broken stream: that is the expected end here.
        Assert.StartsWith(Messages.ErrorPrefix + Messages.AndroidStream, camera.Status.Text);
        Assert.True(sink.Count >= 55, $"frames: {sink.Count} ({decoder.LastMode})");
        Assert.NotNull(decoder.LastMode);
        Assert.Equal(1280 * 720 * 3, sink.Frames[10].Length);
        Assert.InRange(Mean(sink.Frames[10]), 30, 220); // a picture, not black or white
    }

    [Fact]
    public async Task HardwareAndSoftwareDecodingAgree()
    {
        if (!new MediaFoundationDecoder(NullLogger<MediaFoundationDecoder>.Instance).IsSupported) return;
        var units = await MakeClipAsync(1);
        if (units is null) return;
        MediaFoundationDecoder.EnsureStarted();
        var size = new FrameSize(1280, 720);
        var settings = PictureSettings.From(Preferences.Defaults);

        List<byte[]> Decode(DecoderSession session)
        {
            var frames = new List<byte[]>();
            var buffer = new byte[size.FrameBytes];
            var first = true;
            for (var i = 0; i < units.Count; i++)
            {
                var data = units[i];
                if (first) { data = [.. Config(units[0]), .. data]; first = false; }
                session.Decode(data, i * 33_333L, settings, buffer, false, f => frames.Add((byte[])f.Clone()));
            }
            return frames;
        }

        using var cpuSession = DecoderSession.Create(1280, 720, size, NullLogger.Instance, hardware: false);
        var soft = Decode(cpuSession);
        Assert.Equal("software", cpuSession.Description);
        Assert.True(soft.Count >= 25, $"software frames: {soft.Count}");
        using var preferred = DecoderSession.Create(1280, 720, size, NullLogger.Instance);
        if (!preferred.Hardware) return;
        var hard = Decode(preferred);
        Assert.Equal(soft.Count, hard.Count);
        var i10 = 10;
        long diff = 0;
        for (var j = 0; j < soft[i10].Length; j++) diff += Math.Abs(soft[i10][j] - hard[i10][j]);
        var meanDiff = diff / (double)soft[i10].Length;
        Assert.True(meanDiff < 6, $"mean absolute difference between the CPU and GPU conversions: {meanDiff:0.0}");
    }

    [Fact]
    public async Task AFreshSessionOnANewKeyFrameRecoversAfterTheSizeChanges()
    {
        var decoder = new MediaFoundationDecoder(NullLogger<MediaFoundationDecoder>.Instance);
        if (!decoder.IsSupported) return;
        var units = await MakeClipAsync(1);
        if (units is null) return;
        var portrait = await MakeClipAsync(1, "720x1280");
        Assert.NotNull(portrait);
        var one = ScrcpyStream(units, 1280, 720);
        var second = ScrcpyStream(portrait, 720, 1280).Skip(1); // codec id occurs once per connection
        var sink = new RecordingSink();
        await using var camera = new CameraController(new DecodingSource(decoder, new PacedStream([.. one, .. second])), sink, new NoPersistence(),
            CameraTiming.Default, Preferences.Defaults with { Reconnect = false }, NullLogger<CameraController>.Instance);
        camera.RequestStart();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (camera.Status.State != StreamState.Error && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.True(sink.Count >= 50, $"frames: {sink.Count}; {camera.Status.Text}");
    }

    /// <summary>A Media Foundation stand-in that reads a few packets from the shared reader and then fails.</summary>
    private sealed class FailingMediaFoundation(int packetsBeforeFailing) : IProbeableDecoder
    {
        public bool IsSupported => true;
        public void EnsureAvailable(Preferences preferences) { }
        public async Task DecodeAsync(DecoderInput input, Preferences preferences, FrameSize size, FrameOutput output, CameraError failure, CancellationToken ct)
        {
            for (var i = 0; i < packetsBeforeFailing; i++) await input.Packets!.ReadPacketAsync(ct);
            throw new DecoderFailedException("simulated GPU failure");
        }
    }

    [Fact]
    public async Task AutoContinuesWithFFmpegFromTheLastKeyFrameWhenMediaFoundationFails()
    {
        var ffmpeg = FindFFmpeg();
        if (ffmpeg is null) return;
        var units = await MakeClipAsync(3);
        if (units is null) return;

        var adaptive = new AdaptiveVideoDecoder(new FailingMediaFoundation(40), new FFmpegDecoder(new FFmpegLocator(null), NullLogger<FFmpegDecoder>.Instance),
            NullLogger<AdaptiveVideoDecoder>.Instance);
        var notices = new List<string>();
        adaptive.FellBackToFFmpeg += notices.Add;
        var sink = new RecordingSink();
        // 40 packets (session, config and the first 38 pictures) go to the failing decoder, the rest only to ffmpeg, which first replays the group of pictures from its key frame.
        await using var camera = new CameraController(new DecodingSource(adaptive, new PacedStream(ScrcpyStream(units, 1280, 720))), sink, new NoPersistence(),
            CameraTiming.Default, Preferences.Defaults with { Reconnect = false }, NullLogger<CameraController>.Instance);
        camera.RequestStart();
        var deadline = DateTime.UtcNow.AddSeconds(40);
        while (camera.Status.State != StreamState.Error && DateTime.UtcNow < deadline) await Task.Delay(20);

        Assert.Equal(["simulated GPU failure"], notices);
        Assert.True(adaptive.MediaFoundationFailed);
        // The failing stand-in showed nothing; ffmpeg starts at the last key frame (picture 30 of 90) and loses no picture after it.
        Assert.True(sink.Count >= 58, $"frames: {sink.Count}");
    }

    // ---- colour space ----

    /// <summary>Y 140, Cb 110, Cr 150 (a warm tone) and its RGB under each colour space, from the BT.601/BT.709 equations.</summary>
    private const byte ToneY = 140, ToneCb = 110, ToneCr = 150;

    public static TheoryData<bool, bool, int?, int, int, int> ToneByVui => new()
    {
        // hardware, full range, VUI matrix (null: no VUI at all), expected R, G, B
        { false, false, null, 179, 134, 108 },
        { false, false, 1, 184, 136, 106 },
        { false, true, 6, 171, 130, 108 },
        { false, true, 1, 175, 133, 107 },
        { true, false, null, 179, 134, 108 },
        { true, false, 1, 184, 136, 106 },
        { true, true, 6, 171, 130, 108 },
        { true, true, 1, 175, 133, 107 },
    };

    private static (int R, int G, int B) Centre(byte[] frame, FrameSize size)
    {
        var o = (size.Height / 2 * size.Width + size.Width / 2) * 3;
        return (frame[o + 2], frame[o + 1], frame[o]);
    }

    private static void AssertTone((int R, int G, int B) actual, int r, int g, int b, int tolerance, string what)
    {
        Assert.True(Math.Abs(actual.R - r) <= tolerance && Math.Abs(actual.G - g) <= tolerance && Math.Abs(actual.B - b) <= tolerance,
            $"{what}: got RGB {actual}, expected ({r}, {g}, {b}) ± {tolerance}");
    }

    /// <summary>
    /// The stream's VUI decides the matrix and range on both paths, the same for every picture of the stream: the regression for
    /// pictures whose tint depended on what the decoder's output type happened to report.
    /// </summary>
    [Theory]
    [MemberData(nameof(ToneByVui))]
    public void DecodesKnownSamplesWithTheColourSpaceOfTheVui(bool hardware, bool fullRange, int? matrix, int r, int g, int b)
    {
        if (!new MediaFoundationDecoder(NullLogger<MediaFoundationDecoder>.Instance).IsSupported) return;
        MediaFoundationDecoder.EnsureStarted();
        const int w = 320, h = 240;
        (bool, int?)? vui = matrix is null && !fullRange ? null : (fullRange, matrix);
        var sps = SyntheticH264.Sps(w, h, vui);
        Assert.True(SpsInfo.TryParse(H264.FindNal(sps, H264.NalSps), out var info));
        var size = new FrameSize(w, h);
        using var session = hardware
            ? DecoderSession.Create(w, h, size, NullLogger.Instance, info.Color)
            : DecoderSession.Create(w, h, size, NullLogger.Instance, hardware: false, info.Color);
        if (hardware && !session.Hardware) return; // no DXVA here
        var frame = new byte[size.FrameBytes];
        var tones = new List<(int R, int G, int B)>();
        for (var i = 0; i < 12; i++)
        {
            byte[] data = [.. (i == 0 ? [.. sps, .. SyntheticH264.Pps()] : Array.Empty<byte>()), .. SyntheticH264.Idr(w, h, ToneY, ToneCb, ToneCr, i)];
            session.Decode(data, i * 33_333L, PictureSettings.From(Preferences.Defaults with { Mirror = false }), frame, false, f => tones.Add(Centre(f, size)));
        }
        Assert.True(tones.Count >= 8, $"decoded {tones.Count} pictures ({session.Description})");
        foreach (var t in tones) AssertTone(t, r, g, b, hardware ? 4 : 2, session.Description);
        Assert.Single(tones.Distinct()); // no picture differs from the others
    }

    [Fact]
    public async Task TheTintFollowsTheStreamAndStaysPutBetweenPictures()
    {
        var decoder = new MediaFoundationDecoder(NullLogger<MediaFoundationDecoder>.Instance);
        if (!decoder.IsSupported) return;
        const int w = 320, h = 240;
        List<byte[]> Units((bool, int?)? vui, int count) =>
            [.. Enumerable.Range(0, count).Select(i => (byte[])[.. SyntheticH264.Sps(w, h, vui), .. SyntheticH264.Pps(), .. SyntheticH264.Idr(w, h, ToneY, ToneCb, ToneCr, i)])];
        // An untagged stream, then the encoder starts announcing BT.709 (new parameter sets, as after a restart of the encoder).
        var first = ScrcpyStream(Units(null, 30), w, h);
        var second = ScrcpyStream(Units((false, 1), 30), w, h).Skip(1);
        var sink = new RecordingSink();
        var prefs = Preferences.Defaults with { Reconnect = false, Mirror = false };
        await using var camera = new CameraController(new DecodingSource(decoder, new PacedStream([.. first, .. second], 10)), sink, new NoPersistence(),
            CameraTiming.Default, prefs, NullLogger<CameraController>.Instance);
        camera.RequestStart();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (camera.Status.State != StreamState.Error && DateTime.UtcNow < deadline) await Task.Delay(20);

        var size = new FrameSize(1280, 720);
        List<(int R, int G, int B)> tones;
        lock (sink.Frames) tones = [.. sink.Frames.Select(f => Centre(f, size))];
        Assert.True(tones.Count >= 40, $"frames: {tones.Count} ({decoder.LastMode}); {camera.Status.Text}");
        var tolerance = decoder.LastMode?.StartsWith("DXVA") == true ? 4 : 2;
        var bt601 = tones.Where(t => Math.Abs(t.R - 179) <= tolerance).ToList();
        var bt709 = tones.Where(t => Math.Abs(t.R - 184) <= tolerance && Math.Abs(t.R - 179) > tolerance).ToList();
        // Every picture is one of the two, the BT.601 ones first, and the tint switches exactly once.
        Assert.Equal(tones.Count, bt601.Count + bt709.Count);
        Assert.True(bt601.Count >= 20 && bt709.Count >= 20, $"BT.601: {bt601.Count}, BT.709: {bt709.Count}");
        var switches = tones.Zip(tones.Skip(1)).Count(p => p.First != p.Second);
        Assert.Equal(1, switches);
        AssertTone(tones[0], 179, 134, 108, tolerance, "untagged");
        AssertTone(tones[^1], 184, 136, 106, tolerance, "BT.709");
    }
}
