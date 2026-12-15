using System.Buffers.Binary;
using AndroidCamera.Core;
using AndroidCamera.Core.Abstractions;
using AndroidCamera.Core.Video;
using Microsoft.Extensions.Logging.Abstractions;

namespace AndroidCamera.Core.Tests;

/// <summary>Builds scrcpy video streams for the tests.</summary>
internal static class ScrcpyStreams
{
    /// <summary>The codec id the server sends first (4 bytes); the size follows in a session packet.</summary>
    public static byte[] Header(int w = 0, int h = 0)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, ScrcpyPacketSource.H264Codec);
        return w == 0 ? b : [.. b, .. Session(w, h)];
    }

    public static byte[] Session(int w, int h)
    {
        var b = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(b, 0x80000000);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(4), (uint)w);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8), (uint)h);
        return b;
    }

    public static byte[] Packet(byte[] payload, long pts = 0, bool config = false, bool key = false)
    {
        var b = new byte[12 + payload.Length];
        var flags = (ulong)pts | (config ? 1UL << 62 : 0) | (key ? 1UL << 61 : 0);
        BinaryPrimitives.WriteUInt64BigEndian(b, flags);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8), (uint)payload.Length);
        payload.CopyTo(b, 12);
        return b;
    }

    public static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    /// <summary>A minimal baseline-profile SPS NAL (with header byte) for the given macroblock counts and crop.</summary>
    /// <param name="vui">Writes a VUI: an aspect ratio, then the video signal type with the range flag and, when <c>Matrix</c> is set, a colour description.</param>
    public static byte[] Sps(int widthMbs, int heightMbs, int cropRight = 0, int cropBottom = 0, (bool FullRange, int? Matrix)? vui = null)
    {
        var w = new BitWriter();
        w.Bits(66, 8); w.Bits(0xC0, 8); w.Bits(31, 8); // profile, constraints, level
        w.Ue(0);       // sps id
        w.Ue(0);       // log2_max_frame_num - 4
        w.Ue(2);       // poc type 2
        w.Ue(1);       // max ref frames
        w.Bits(0, 1);  // gaps
        w.Ue((uint)widthMbs - 1);
        w.Ue((uint)heightMbs - 1);
        w.Bits(1, 1);  // frame_mbs_only
        w.Bits(1, 1);  // direct 8x8
        if (cropRight + cropBottom > 0)
        {
            w.Bits(1, 1); w.Ue(0); w.Ue((uint)cropRight); w.Ue(0); w.Ue((uint)cropBottom);
        }
        else
        {
            w.Bits(0, 1);
        }
        if (vui is { } v)
        {
            w.Bits(1, 1);                                   // vui_parameters_present
            w.Bits(1, 1); w.Bits(255, 8); w.Bits(1, 16); w.Bits(1, 16); // aspect ratio: Extended_SAR 1:1
            w.Bits(0, 1);                                   // overscan_info_present
            w.Bits(1, 1); w.Bits(5, 3);                     // video_signal_type_present, video_format
            w.Bits(v.FullRange ? 1u : 0u, 1);
            w.Bits(v.Matrix is null ? 0u : 1u, 1);          // colour_description_present
            if (v.Matrix is { } m) { w.Bits(1, 8); w.Bits(1, 8); w.Bits((uint)m, 8); }
            w.Bits(0, 1); w.Bits(0, 1); w.Bits(0, 1); w.Bits(0, 1); w.Bits(0, 1); w.Bits(0, 1); // chroma loc, timing, hrd x2, pic_struct, restriction
        }
        else
        {
            w.Bits(0, 1);  // vui
        }
        w.Bits(1, 1);  // rbsp stop bit
        return [0x67, .. w.ToBytes()];
    }

    private sealed class BitWriter
    {
        private readonly List<bool> _bits = [];
        public void Bits(uint v, int n) { for (var i = n - 1; i >= 0; i--) _bits.Add(((v >> i) & 1) == 1); }
        public void Ue(uint v)
        {
            var x = v + 1;
            var len = 32 - System.Numerics.BitOperations.LeadingZeroCount(x);
            Bits(0, len - 1);
            Bits(x, len);
        }
        public byte[] ToBytes()
        {
            var bytes = new byte[(_bits.Count + 7) / 8];
            for (var i = 0; i < _bits.Count; i++) if (_bits[i]) bytes[i / 8] |= (byte)(0x80 >> (i % 8));
            return bytes;
        }
    }
}

public class H264Tests
{
    [Fact]
    public void SplitsNalsWithThreeAndFourByteStartCodes()
    {
        byte[] data = [0, 0, 0, 1, 0x67, 1, 2, 0, 0, 1, 0x68, 3, 0, 0, 0, 1, 0x65, 9, 9, 9];
        var nals = H264.SplitNals(data);
        Assert.Equal(3, nals.Count);
        Assert.Equal((4, 3), nals[0]); // SPS: 67 01 02, the zero before the next start code is not part of it
        Assert.Equal(0x68, data[nals[1].Offset]);
        Assert.Equal(2, nals[1].Length);
        Assert.Equal((16, 4), nals[2]);
        Assert.Equal(H264.NalSps, H264.NalType(0x67));
        Assert.True(H264.ContainsIdr(data));
        Assert.False(H264.ContainsIdr(data.AsSpan(0, 11)));
        Assert.Equal([0x68, 3], H264.FindNal(data, H264.NalPps).ToArray());
        Assert.Empty(H264.SplitNals([1, 2, 3]));
    }

    [Fact]
    public void SpsGivesTheCroppedPictureSize()
    {
        // 1920x1080: 120x68 macroblocks cropped by 8 rows (4 crop units of 2).
        Assert.True(SpsInfo.TryParse(ScrcpyStreams.Sps(120, 68, 0, 4), out var hd));
        Assert.Equal((1920, 1080), (hd.Width, hd.Height));
        Assert.True(SpsInfo.TryParse(ScrcpyStreams.Sps(80, 36), out var plain));
        Assert.Equal((1280, 576), (plain.Width, plain.Height));
        Assert.True(SpsInfo.TryParse(ScrcpyStreams.Sps(45, 80), out var portrait));
        Assert.Equal((720, 1280), (portrait.Width, portrait.Height)); // rotation: the same parser gives the new size
    }

    [Fact]
    public void NormalizesTheSpsForHardwareDecoders()
    {
        var sps = ScrcpyStreams.Sps(120, 68, 0, 4); // level 31 (3.1)
        byte[] data = [0, 0, 0, 1, .. sps, 0, 0, 0, 1, 0x68, 0xCE, 0, 0, 1, 0x65, 1, 2];
        Assert.True(H264.NormalizeSps(data, 42));
        Assert.Equal(42, data[4 + 3]);
        Assert.Equal(0xC0 | 0x40, data[4 + 2]); // constraint_set0 and 1: Constrained Baseline
        Assert.False(H264.NormalizeSps(data, 42)); // already there
        Assert.True(SpsInfo.TryParse(H264.FindNal(data, H264.NalSps), out var info));
        Assert.Equal((1920, 1080, 42), (info.Width, info.Height, info.LevelIdc));
        Assert.Equal(0x68, H264.FindNal(data, H264.NalPps)[0]); // the other NAL units are untouched
    }

    [Fact]
    public void SpsGivesTheColourSpaceOfItsVui()
    {
        SpsInfo Parse((bool, int?)? vui)
        {
            Assert.True(SpsInfo.TryParse(ScrcpyStreams.Sps(120, 68, 0, 4, vui), out var info));
            Assert.Equal((1920, 1080), (info.Width, info.Height)); // the VUI does not disturb the size
            return info;
        }
        Assert.Equal(YuvColorSpace.Default, Parse(null).Color);                           // no VUI: BT.601 limited, like ffmpeg
        Assert.Equal(new YuvColorSpace(false, false), Parse((false, null)).Color);        // range only, no colour description
        Assert.Equal(new YuvColorSpace(false, true), Parse((true, null)).Color);
        Assert.Equal(new YuvColorSpace(true, false), Parse((false, 1)).Color);           // BT.709
        Assert.Equal(new YuvColorSpace(false, true), Parse((true, 6)).Color);            // BT.601 (SMPTE 170M), full range
        Assert.Equal(new YuvColorSpace(false, false), Parse((false, 5)).Color);          // BT.601 (BT.470BG)
        Assert.Equal(new YuvColorSpace(false, false), Parse((false, 2)).Color);          // unspecified
        Assert.Equal(new YuvColorSpace(true, false), Parse((false, 9)).Color);           // BT.2020: nearest is BT.709
    }

    [Fact]
    public void SpsRejectsGarbage()
    {
        Assert.False(SpsInfo.TryParse([0x67, 1], out _));
        Assert.False(SpsInfo.TryParse([0x68, 1, 2, 3, 4, 5], out _)); // a PPS
        Assert.False(SpsInfo.TryParse([], out _));
    }
}

public class ScrcpyStreamTests
{
    private static readonly byte[] Sps = ScrcpyStreams.Sps(80, 45);
    private static readonly byte[] Config = [0, 0, 0, 1, .. Sps, 0, 0, 0, 1, 0x68, 0xCE];
    private static readonly byte[] Idr = [0, 0, 0, 1, 0x65, 1, 2, 3];
    private static readonly byte[] P1 = [0, 0, 0, 1, 0x41, 4, 5];
    private static readonly byte[] P2 = [0, 0, 0, 1, 0x41, 6];

    private static byte[] Stream(params byte[][] packets) => ScrcpyStreams.Concat([ScrcpyStreams.Header(1280, 720), .. packets]); // codec id, session packet, packets

    [Fact]
    public async Task ReadsSessionAndPacketsWithFlagsAndTimestamps()
    {
        var src = new ScrcpyPacketSource(new MemoryStream(Stream(
            ScrcpyStreams.Packet(Config, config: true),
            ScrcpyStreams.Packet(Idr, pts: 1_000, key: true),
            ScrcpyStreams.Packet(P1, pts: 34_000))));
        var session = await src.ReadPacketAsync(default);
        Assert.True(session!.IsSession);
        Assert.Equal((1280, 720), (session.Width, session.Height));
        Assert.Empty(session.Data);
        var a = await src.ReadPacketAsync(default);
        var b = await src.ReadPacketAsync(default);
        var c = await src.ReadPacketAsync(default);
        Assert.True(a!.IsConfig);
        Assert.False(a.IsKeyFrame);
        Assert.Equal(Config, a.Data);
        Assert.True(b!.IsKeyFrame && !b.IsConfig);
        Assert.Equal(1_000, b.PtsMicros);
        Assert.False(c!.IsKeyFrame);
        Assert.Equal(34_000, c.PtsMicros);
        Assert.Null(await src.ReadPacketAsync(default)); // end of the stream
    }

    [Fact]
    public async Task RejectsAnotherCodec()
    {
        var bad = ScrcpyStreams.Header();
        bad[0] = 0x61;
        await Assert.ThrowsAsync<InvalidDataException>(() => new ScrcpyPacketSource(new MemoryStream(bad)).ReadCodecAsync(default));
        await Assert.ThrowsAsync<EndOfStreamException>(() => new ScrcpyPacketSource(new MemoryStream([1, 2])).ReadCodecAsync(default));
    }

    /// <summary>Delivers the bytes a few at a time, like a socket.</summary>
    private sealed class Trickle(byte[] data, int chunk) : Stream
    {
        private int _pos;
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => data.Length; public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(Math.Min(count, chunk), data.Length - _pos);
            Array.Copy(data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task ReassemblesPacketsFromSmallReadsAndReportsBufferedOnes()
    {
        var src = new ScrcpyPacketSource(new Trickle(Stream(ScrcpyStreams.Packet(Idr, 1, key: true), ScrcpyStreams.Packet(P1, 2)), 5));
        await src.ReadPacketAsync(default); // the session packet
        var first = await src.ReadPacketAsync(default);
        Assert.Equal(Idr, first!.Data);
        Assert.False(src.HasCompletePacketBuffered); // 5-byte reads: the next packet has not arrived whole

        var all = new ScrcpyPacketSource(new MemoryStream(Stream(ScrcpyStreams.Packet(Idr, 1, key: true), ScrcpyStreams.Packet(P1, 2))));
        await all.ReadPacketAsync(default); // the session packet
        await all.ReadPacketAsync(default);
        Assert.True(all.HasCompletePacketBuffered); // everything was read at once
        await all.ReadPacketAsync(default);
        Assert.False(all.HasCompletePacketBuffered);
    }

    [Fact]
    public async Task ReplayStartsAtTheLastKeyFrame()
    {
        var src = new ScrcpyPacketSource(new MemoryStream(Stream(
            ScrcpyStreams.Packet(Config, config: true),
            ScrcpyStreams.Packet(Idr, 1, key: true),
            ScrcpyStreams.Packet(P1, 2),
            ScrcpyStreams.Packet(Idr, 3, key: true),
            ScrcpyStreams.Packet(P2, 4))));
        Assert.Empty(src.Replay());
        while (await src.ReadPacketAsync(default) is not null) { }
        var replay = src.Replay();
        Assert.Equal([Config, Idr, P2], replay.Select(p => p.Data).ToArray()); // config, then from the second key frame
    }

    [Fact]
    public async Task AnnexBStreamConcatenatesPayloadsAndCanReplay()
    {
        var bytes = Stream(ScrcpyStreams.Packet(Config, config: true), ScrcpyStreams.Packet(Idr, 1, key: true), ScrcpyStreams.Packet(P1, 2), ScrcpyStreams.Packet(P2, 3));
        var live = new ScrcpyAnnexBStream(new ScrcpyPacketSource(new MemoryStream(bytes)), replay: false);
        using var ms = new MemoryStream();
        await live.CopyToAsync(ms);
        Assert.Equal(ScrcpyStreams.Concat(Config, Idr, P1, P2), ms.ToArray());

        // A decoder took the first three packets, then handed over: the new one starts at the key frame and continues live.
        var src = new ScrcpyPacketSource(new MemoryStream(bytes));
        for (var i = 0; i < 4; i++) await src.ReadPacketAsync(default); // session, config, key frame, one more
        var takeover = new ScrcpyAnnexBStream(src, replay: true);
        using var rest = new MemoryStream();
        await takeover.CopyToAsync(rest);
        Assert.Equal(ScrcpyStreams.Concat(Config, Idr, P1, P2), rest.ToArray());
    }
}

public class Nv12ConverterTests
{
    private static (byte[] Y, byte[] UV) Solid(int w, int h, byte y, byte u, byte v)
    {
        var yy = Enumerable.Repeat(y, w * h).ToArray();
        var uv = new byte[w * h / 2];
        for (var i = 0; i < uv.Length; i += 2) { uv[i] = u; uv[i + 1] = v; }
        return (yy, uv);
    }

    [Fact]
    public void BlackAndWhiteMapToTheFullRange()
    {
        var c = new Nv12Converter(64, 36);
        var frame = new byte[64 * 36 * 3];
        var (y, uv) = Solid(64, 36, 235, 128, 128);
        c.Convert(y, 64, uv, 64, 64, 36, new PictureSettings(100, false, 0, 100, 100), YuvColorSpace.Default, frame);
        Assert.All(frame, b => Assert.InRange((int)b, 253, 255));
        (y, uv) = Solid(64, 36, 16, 128, 128);
        c.Convert(y, 64, uv, 64, 64, 36, new PictureSettings(100, false, 0, 100, 100), YuvColorSpace.Default, frame);
        Assert.All(frame, b => Assert.InRange((int)b, 0, 2));
    }

    public static TheoryData<bool, bool, byte, byte, byte, int, int, int> KnownColours => new()
    {
        // Reference values from the BT.601/BT.709 equations: pure red in BT.601 limited range, then one warm tone read with each
        // matrix and range (the matrix and the range each move it by several levels), then full-range black and white.
        { false, false, 81, 90, 240, 255, 0, 0 },
        { false, false, 140, 110, 150, 179, 134, 108 },
        { true, false, 140, 110, 150, 184, 136, 106 },
        { false, true, 140, 110, 150, 171, 130, 108 },
        { true, true, 140, 110, 150, 175, 133, 107 },
        { false, true, 0, 128, 128, 0, 0, 0 },
        { false, true, 255, 128, 128, 255, 255, 255 },
    };

    [Theory]
    [MemberData(nameof(KnownColours))]
    public void ConvertsWithTheStreamsMatrixAndRange(bool bt709, bool fullRange, byte y, byte u, byte v, int r, int g, int b)
    {
        var c = new Nv12Converter(16, 16);
        var frame = new byte[16 * 16 * 3];
        var (yy, uv) = Solid(16, 16, y, u, v);
        c.Convert(yy, 16, uv, 16, 16, 16, new PictureSettings(100, false, 0, 100, 100), new YuvColorSpace(bt709, fullRange), frame);
        Assert.InRange(frame[2], r - 2, r + 2);
        Assert.InRange(frame[1], g - 2, g + 2);
        Assert.InRange(frame[0], b - 2, b + 2);
        for (var i = 3; i < frame.Length; i++) Assert.Equal(frame[i % 3], frame[i]); // every pixel the same
    }

    [Fact]
    public void FourByThreeIsLetterboxedNotStretched()
    {
        var c = new Nv12Converter(64, 36);
        var frame = new byte[64 * 36 * 3];
        var (y, uv) = Solid(32, 24, 235, 128, 128); // 4:3 into 16:9
        c.Convert(y, 32, uv, 32, 32, 24, new PictureSettings(100, false, 0, 100, 100), YuvColorSpace.Default, frame);
        var box = PictureSettings.Letterbox(32, 24, 64, 36);
        Assert.Equal((8, 0, 48, 36), (box.X, box.Y, box.Width, box.Height));
        Assert.Equal(0, frame[(10 * 64 + 2) * 3]);            // left bar
        Assert.True(frame[(10 * 64 + 32) * 3] > 250);          // picture
        Assert.Equal(0, frame[(10 * 64 + 62) * 3]);            // right bar
    }

    [Fact]
    public void MirrorFlipsHorizontallyAndZoomCropsTheCentre()
    {
        const int w = 32, h = 16;
        var y = new byte[w * h];
        for (var r = 0; r < h; r++) for (var x = 0; x < w; x++) y[r * w + x] = (byte)(x < w / 2 ? 235 : 16); // left half white
        var uv = new byte[w * h / 2];
        Array.Fill(uv, (byte)128);
        var c = new Nv12Converter(w, h);
        var frame = new byte[w * h * 3];
        c.Convert(y, w, uv, w, w, h, new PictureSettings(100, false, 0, 100, 100), YuvColorSpace.Default, frame);
        Assert.True(frame[(8 * w + 2) * 3] > 250 && frame[(8 * w + 29) * 3] < 5);
        c.Convert(y, w, uv, w, w, h, new PictureSettings(100, true, 0, 100, 100), YuvColorSpace.Default, frame);
        Assert.True(frame[(8 * w + 2) * 3] < 5 && frame[(8 * w + 29) * 3] > 250);
        c.Convert(y, w, uv, w, w, h, new PictureSettings(200, false, 0, 100, 100), YuvColorSpace.Default, frame);
        // 2x zoom keeps the middle half: the white/black edge stays in the centre, and the picture still fills the frame.
        Assert.True(frame[(8 * w + 4) * 3] > 250 && frame[(8 * w + 27) * 3] < 5);
    }

    [Fact]
    public void BrightnessContrastAndSaturationAdjust()
    {
        var c = new Nv12Converter(16, 16);
        var frame = new byte[16 * 16 * 3];
        var (y, uv) = Solid(16, 16, 126, 128, 128); // mid grey, about 128
        c.Convert(y, 16, uv, 16, 16, 16, new PictureSettings(100, false, 20, 100, 100), YuvColorSpace.Default, frame);
        Assert.InRange((int)frame[0], 170, 185);               // +0.2 brightness
        c.Convert(y, 16, uv, 16, 16, 16, new PictureSettings(100, false, 0, 100, 0), YuvColorSpace.Default, frame);
        Assert.Equal(frame[0], frame[2]);                      // no saturation: neutral stays neutral
        var (cy, cuv) = Solid(16, 16, 100, 90, 200);           // a coloured picture
        c.Convert(cy, 16, cuv, 16, 16, 16, new PictureSettings(100, false, 0, 100, 0), YuvColorSpace.Default, frame);
        Assert.InRange(Math.Abs(frame[0] - frame[2]), 0, 1);   // saturation 0 gives grey
    }

    [Fact]
    public void ZoomAndLetterboxMatchTheFfmpegFilterGeometry()
    {
        var p = new PictureSettings(150, false, 0, 100, 100);
        var crop = p.CropRect(1920, 1080);
        Assert.Equal((320, 180, 1280, 720), (crop.X, crop.Y, crop.Width, crop.Height));
        Assert.Equal((0, 0, 1920, 1080), new PictureSettings(100, false, 0, 100, 100).CropRect(1920, 1080));
        Assert.Equal((0, 0, 1280, 720), PictureSettings.Letterbox(1920, 1080, 1280, 720));
        Assert.Equal((438, 0, 404, 720), PictureSettings.Letterbox(1080, 1920, 1280, 720)); // portrait phone: pillarbox
    }
}

public class AdaptiveDecoderTests
{
    private sealed class FakeDecoder(string name, List<string> log) : IProbeableDecoder
    {
        public bool IsSupported { get; set; } = true;
        public Exception? FailWith { get; set; }
        public bool Available { get; set; } = true;
        public DecoderInput? LastInput { get; private set; }
        public int Calls;

        public void EnsureAvailable(Preferences preferences)
        {
            if (!Available) throw CameraException.Of(CameraError.NoFFmpeg);
        }

        public Task DecodeAsync(DecoderInput input, Preferences preferences, FrameSize size, FrameOutput output, CameraError failure, CancellationToken ct)
        {
            log.Add(name);
            Calls++;
            LastInput = input;
            return FailWith is null ? Task.CompletedTask : Task.FromException(FailWith);
        }
    }

    private static (AdaptiveVideoDecoder Decoder, FakeDecoder Mf, FakeDecoder Ff, List<string> Log) Make()
    {
        var log = new List<string>();
        var mf = new FakeDecoder("mf", log);
        var ff = new FakeDecoder("ffmpeg", log);
        return (new AdaptiveVideoDecoder(mf, ff, NullLogger<AdaptiveVideoDecoder>.Instance), mf, ff, log);
    }

    private static DecoderInput Scrcpy() => new(DecoderInputKind.ScrcpyVideo, new MemoryStream(ScrcpyStreams.Header(1280, 720)));
    private static Task Run(AdaptiveVideoDecoder d, DecoderInput input, string choice, Preferences? p = null) =>
        d.DecodeAsync(input, (p ?? Preferences.Defaults) with { Decoder = choice }, new FrameSize(1280, 720), null!, CameraError.AndroidStream, default);

    [Theory]
    [InlineData(DecoderChoice.Auto, "mf")]
    [InlineData(DecoderChoice.MediaFoundation, "mf")]
    [InlineData(DecoderChoice.FFmpeg, "ffmpeg")]
    public async Task AndroidStreamGoesToTheChosenDecoder(string choice, string expected)
    {
        var (d, _, _, log) = Make();
        await Run(d, Scrcpy(), choice);
        Assert.Equal([expected], log);
    }

    [Fact]
    public async Task IPhoneInputsAlwaysUseFFmpeg()
    {
        var (d, _, _, log) = Make();
        await Run(d, new DecoderInput(DecoderInputKind.RtspUrl, Address: "rtsp://h/x"), DecoderChoice.MediaFoundation);
        await Run(d, new DecoderInput(DecoderInputKind.MjpegUrl, Address: "http://h/x"), DecoderChoice.Auto);
        Assert.Equal(["ffmpeg", "ffmpeg"], log);
    }

    [Fact]
    public async Task AutoSwitchesToFFmpegOnceAndSaysSo()
    {
        var (d, mf, ff, log) = Make();
        mf.FailWith = new DecoderFailedException("the GPU driver reset");
        var notices = new List<string>();
        d.FellBackToFFmpeg += notices.Add;

        var input = Scrcpy();
        await Run(d, input, DecoderChoice.Auto);
        Assert.Equal(["mf", "ffmpeg"], log);
        Assert.Equal(["the GPU driver reset"], notices);
        Assert.True(d.MediaFoundationFailed);
        Assert.True(ff.LastInput!.Replay);                         // ffmpeg continues from the last key frame
        Assert.Same(mf.LastInput!.Packets, ff.LastInput.Packets);  // over the same stream reader

        await Run(d, Scrcpy(), DecoderChoice.Auto);                // a later stream does not try again
        Assert.Equal(["mf", "ffmpeg", "ffmpeg"], log);
        Assert.Single(notices);

        await Assert.ThrowsAsync<CameraException>(() => Run(d, Scrcpy(), DecoderChoice.MediaFoundation)); // choosing it explicitly does
        Assert.Equal("mf", log[^1]);
    }

    [Fact]
    public async Task ExplicitMediaFoundationReportsTheFailureInsteadOfSwitching()
    {
        var (d, mf, _, log) = Make();
        mf.FailWith = new DecoderFailedException("no hardware");
        var e = await Assert.ThrowsAsync<CameraException>(() => Run(d, Scrcpy(), DecoderChoice.MediaFoundation));
        Assert.Equal(CameraError.AndroidStream, e.Kind);
        Assert.Contains("no hardware", e.Message);
        Assert.Equal(["mf"], log);
    }

    [Fact]
    public async Task StreamErrorsAreNotDecoderFailures()
    {
        var (d, mf, _, log) = Make();
        mf.FailWith = CameraException.Of(CameraError.AndroidStream);
        await Assert.ThrowsAsync<CameraException>(() => Run(d, Scrcpy(), DecoderChoice.Auto));
        Assert.Equal(["mf"], log);
        Assert.False(d.MediaFoundationFailed);
    }

    [Fact]
    public async Task WithoutMediaFoundationAutoUsesFFmpeg()
    {
        var (d, mf, _, log) = Make();
        mf.IsSupported = false;
        await Run(d, Scrcpy(), DecoderChoice.Auto);
        Assert.Equal(["ffmpeg"], log);
    }

    [Fact]
    public void FFmpegIsRequiredOnlyWhereItWillBeUsed()
    {
        var (d, mf, ff, _) = Make();
        ff.Available = false; // no ffmpeg on the machine
        d.EnsureAvailable(Preferences.Defaults);                                              // Android, Auto: fine
        d.EnsureAvailable(Preferences.Defaults with { Decoder = DecoderChoice.MediaFoundation });
        Assert.Equal(CameraError.NoFFmpeg, Assert.Throws<CameraException>(() => d.EnsureAvailable(Preferences.Defaults with { Decoder = DecoderChoice.FFmpeg })).Kind);
        var iphone = Preferences.Defaults with { Source = Sources.IOSWiFi, Endpoint = "rtsp://h/x" };
        Assert.Equal(CameraError.NoFFmpeg, Assert.Throws<CameraException>(() => d.EnsureAvailable(iphone)).Kind);

        mf.IsSupported = false;                                                               // no Media Foundation either
        Assert.Equal(CameraError.NoFFmpeg, Assert.Throws<CameraException>(() => d.EnsureAvailable(Preferences.Defaults)).Kind);
        Assert.Throws<CameraException>(() => d.EnsureAvailable(Preferences.Defaults with { Decoder = DecoderChoice.MediaFoundation }));
    }
}
