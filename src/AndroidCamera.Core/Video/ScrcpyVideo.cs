using System.Buffers.Binary;

namespace AndroidCamera.Core.Video;

public enum VideoPacketKind
{
    /// <summary>A change of the picture size (the server sends one at the start and whenever the size changes); no payload.</summary>
    Session,
    /// <summary>SPS and PPS (no picture).</summary>
    Config,
    Frame,
}

/// <summary>One packet of the scrcpy video stream.</summary>
/// <param name="IsKeyFrame">An IDR picture.</param>
/// <param name="PtsMicros">Presentation timestamp in microseconds (meaningless for config packets).</param>
public sealed record VideoPacket(VideoPacketKind Kind, bool IsKeyFrame, long PtsMicros, byte[] Data, int Width = 0, int Height = 0)
{
    public bool IsConfig => Kind == VideoPacketKind.Config;
    public bool IsSession => Kind == VideoPacketKind.Session;
}

/// <summary>
/// Reads the scrcpy 5.0 video stream: the codec id (4 bytes), then packets. A session packet (0x80000000, width, height; 12 bytes)
/// announces a picture size; every other packet has a 12-byte header: a 64-bit word (bit 62 config, bit 61 key frame, the rest the
/// timestamp in microseconds) and the payload size, then the H.264 Annex B payload. Reads whole packets from its own buffer, so it can
/// tell whether another packet has already arrived (the decoder uses that to skip the conversion of frames it is already late for),
/// and it keeps the packets since the last key frame, so another decoder can take over the stream mid-way.
/// </summary>
public sealed class ScrcpyPacketSource
{
    private const int HeaderSize = 12;
    private const int MaxPacket = 16 << 20;
    private const int MaxGopBytes = 24 << 20;
    private const uint SessionMarker = 0x80000000;
    private const ulong ConfigFlag = 1UL << 62, KeyFlag = 1UL << 61;
    public const uint H264Codec = 0x68323634; // "h264"

    private readonly Stream _stream;
    private byte[] _buf = new byte[1 << 17];
    private int _start, _end;
    private readonly List<VideoPacket> _gop = [];
    private int _gopBytes;
    private VideoPacket? _config;
    private bool _codecRead;

    public ScrcpyPacketSource(Stream stream) => _stream = stream;

    /// <summary>Reads the codec id once.</summary>
    public async Task ReadCodecAsync(CancellationToken ct)
    {
        if (_codecRead) return;
        if (!await EnsureAsync(4, ct).ConfigureAwait(false)) throw new EndOfStreamException("the stream ended before the codec id");
        var id = BinaryPrimitives.ReadUInt32BigEndian(_buf.AsSpan(_start));
        _start += 4;
        if (id != H264Codec) throw new InvalidDataException($"unsupported video codec 0x{id:x8}");
        _codecRead = true;
    }

    /// <summary>The next packet, or null at the end of the stream.</summary>
    public async Task<VideoPacket?> ReadPacketAsync(CancellationToken ct)
    {
        await ReadCodecAsync(ct).ConfigureAwait(false);
        if (!await EnsureAsync(HeaderSize, ct).ConfigureAwait(false)) return null;
        var span = _buf.AsSpan(_start, HeaderSize);
        if ((BinaryPrimitives.ReadUInt32BigEndian(span) & SessionMarker) != 0)
        {
            var session = new VideoPacket(VideoPacketKind.Session, false, 0, [],
                (int)BinaryPrimitives.ReadUInt32BigEndian(span[4..]), (int)BinaryPrimitives.ReadUInt32BigEndian(span[8..]));
            _start += HeaderSize;
            return session;
        }
        var (flags, size) = PeekHeader();
        if (size > MaxPacket) throw new InvalidDataException($"packet of {size} bytes");
        if (!await EnsureAsync(HeaderSize + size, ct).ConfigureAwait(false)) return null;
        var data = _buf.AsSpan(_start + HeaderSize, size).ToArray();
        _start += HeaderSize + size;
        var config = (flags & ConfigFlag) != 0;
        var packet = new VideoPacket(config ? VideoPacketKind.Config : VideoPacketKind.Frame, (flags & KeyFlag) != 0, (long)(flags & ~(ConfigFlag | KeyFlag)), data);
        Remember(packet);
        return packet;
    }

    /// <summary>True when at least one more whole packet is already buffered.</summary>
    public bool HasCompletePacketBuffered
    {
        get
        {
            if (_end - _start < HeaderSize) return false;
            var first = BinaryPrimitives.ReadUInt32BigEndian(_buf.AsSpan(_start));
            if ((first & SessionMarker) != 0) return true;
            var (_, size) = PeekHeader();
            return _end - _start >= HeaderSize + size;
        }
    }

    private (ulong Flags, int Size) PeekHeader()
    {
        var span = _buf.AsSpan(_start, HeaderSize);
        return (BinaryPrimitives.ReadUInt64BigEndian(span), (int)BinaryPrimitives.ReadUInt32BigEndian(span[8..]));
    }

    private void Remember(VideoPacket packet)
    {
        if (packet.IsConfig)
        {
            _config = packet;
            return;
        }
        if (packet.IsKeyFrame)
        {
            _gop.Clear();
            _gopBytes = 0;
        }
        _gop.Add(packet);
        _gopBytes += packet.Data.Length;
        if (_gopBytes > MaxGopBytes)
        {
            _gop.Clear(); // too long a run without a key frame to replay; the next key frame starts a new one
            _gopBytes = 0;
        }
    }

    /// <summary>The last config packet and the packets since the last key frame: enough to start another decoder at a picture it can decode.</summary>
    public IReadOnlyList<VideoPacket> Replay()
    {
        var list = new List<VideoPacket>();
        if (_config is not null) list.Add(_config);
        if (_gop.Count > 0 && _gop[0].IsKeyFrame) list.AddRange(_gop);
        return list;
    }

    private async Task<bool> EnsureAsync(int count, CancellationToken ct)
    {
        while (_end - _start < count)
        {
            if (_start > 0)
            {
                Buffer.BlockCopy(_buf, _start, _buf, 0, _end - _start);
                _end -= _start;
                _start = 0;
            }
            if (_buf.Length < count) Array.Resize(ref _buf, Math.Max(count, _buf.Length * 2));
            var n = await _stream.ReadAsync(_buf.AsMemory(_end), ct).ConfigureAwait(false);
            if (n == 0) return false;
            _end += n;
        }
        return true;
    }
}

/// <summary>The payloads of a scrcpy video stream as one H.264 Annex B byte stream, for decoders that read raw H.264 (ffmpeg).</summary>
public sealed class ScrcpyAnnexBStream : Stream
{
    private readonly ScrcpyPacketSource _source;
    private readonly Queue<byte[]> _replay;
    private byte[] _current = [];
    private int _offset;

    /// <param name="replay">Start with the packets the source has kept (config and the current group of pictures) instead of the live stream's next packet.</param>
    public ScrcpyAnnexBStream(ScrcpyPacketSource source, bool replay)
    {
        _source = source;
        _replay = new Queue<byte[]>(replay ? source.Replay().Select(p => p.Data) : []);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (_offset >= _current.Length)
        {
            if (_replay.Count > 0)
            {
                _current = _replay.Dequeue();
            }
            else
            {
                var packet = await _source.ReadPacketAsync(cancellationToken).ConfigureAwait(false);
                if (packet is null) return 0;
                _current = packet.Data; // session packets have none
            }
            _offset = 0;
        }
        var n = Math.Min(buffer.Length, _current.Length - _offset);
        _current.AsMemory(_offset, n).CopyTo(buffer);
        _offset += n;
        return n;
    }
}
