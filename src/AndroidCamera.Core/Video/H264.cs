namespace AndroidCamera.Core.Video;

/// <summary>H.264 Annex B helpers.</summary>
public static class H264
{
    public const int NalSlice = 1, NalIdr = 5, NalSei = 6, NalSps = 7, NalPps = 8, NalAud = 9;

    /// <summary>
    /// Finds the NAL units of an Annex B buffer. Each entry is the NAL (header byte included, start code excluded).
    /// </summary>
    public static List<(int Offset, int Length)> SplitNals(ReadOnlySpan<byte> data)
    {
        var nals = new List<(int, int)>();
        int i = 0, start = -1;
        while (i + 2 < data.Length)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
            {
                if (start >= 0) nals.Add((start, TrimZeros(data, start, i)));
                start = i + 3;
                i += 3;
            }
            else
            {
                i++;
            }
        }
        if (start >= 0 && start < data.Length) nals.Add((start, data.Length - start));
        return nals;
    }

    /// <summary>Length of the NAL that spans [start, next start code): the 00 before a 3-byte start code belongs to the next one.</summary>
    private static int TrimZeros(ReadOnlySpan<byte> data, int start, int nextStartCode)
    {
        var end = nextStartCode;
        while (end > start && data[end - 1] == 0) end--;
        return end - start;
    }

    public static int NalType(byte header) => header & 0x1f;

    /// <summary>The first NAL of the given type in an Annex B buffer, or an empty span.</summary>
    public static ReadOnlySpan<byte> FindNal(ReadOnlySpan<byte> data, int type)
    {
        foreach (var (off, len) in SplitNals(data))
            if (len > 0 && NalType(data[off]) == type) return data.Slice(off, len);
        return default;
    }

    /// <summary>
    /// Makes the SPS of a hardware encoder's stream acceptable to hardware decoders (in place): raises level_idc to at least
    /// <paramref name="minLevel"/> (10 × the level, so 42 is level 4.2) and, for the Baseline profile, sets constraint_set1_flag
    /// (Constrained Baseline). Some Android encoders announce level 1.0 for a 1080p picture and plain Baseline, and the Media
    /// Foundation decoder then silently decodes in software. The level only states limits, and hardware encoders never use the
    /// features (ASO, FMO) that plain Baseline allows, so the pictures decode the same. Returns whether anything changed.
    /// </summary>
    public static bool NormalizeSps(byte[] data, int minLevel)
    {
        var changed = false;
        foreach (var (off, len) in SplitNals(data))
        {
            if (len < 4 || NalType(data[off]) != NalSps) continue;
            if (data[off + 3] < minLevel)
            {
                data[off + 3] = (byte)minLevel;
                changed = true;
            }
            if (data[off + 1] == 66 && (data[off + 2] & 0x40) == 0)
            {
                data[off + 2] |= 0x40;
                changed = true;
            }
        }
        return changed;
    }

    public static bool ContainsIdr(ReadOnlySpan<byte> data)
    {
        foreach (var (off, len) in SplitNals(data))
            if (len > 0 && NalType(data[off]) == NalIdr) return true;
        return false;
    }
}

/// <summary>What a sequence parameter set says about the picture.</summary>
public readonly record struct SpsInfo(int Width, int Height, int ProfileIdc, int LevelIdc, int MaxNumReorderFrames)
{
    /// <summary>The colour space the VUI announces, or <see cref="YuvColorSpace.Default"/> when it says nothing.</summary>
    public YuvColorSpace Color { get; init; } = YuvColorSpace.Default;

    /// <param name="nal">The SPS NAL unit including its header byte.</param>
    public static bool TryParse(ReadOnlySpan<byte> nal, out SpsInfo info)
    {
        info = default;
        if (nal.Length < 5 || H264.NalType(nal[0]) != H264.NalSps) return false;
        var rbsp = RemoveEmulationPrevention(nal[1..]);
        var r = new BitReader(rbsp);
        try
        {
            var profile = (int)r.ReadBits(8);
            r.ReadBits(8); // constraint flags and reserved bits
            var level = (int)r.ReadBits(8);
            r.ReadUe(); // sps id
            var chroma = 1;
            if (profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
            {
                chroma = (int)r.ReadUe();
                if (chroma == 3) r.ReadBits(1);
                r.ReadUe(); r.ReadUe(); r.ReadBits(1);
                if (r.ReadBits(1) == 1)
                {
                    var lists = chroma != 3 ? 8 : 12;
                    for (var i = 0; i < lists; i++)
                        if (r.ReadBits(1) == 1) SkipScalingList(ref r, i < 6 ? 16 : 64);
                }
            }
            r.ReadUe(); // log2_max_frame_num_minus4
            var pocType = r.ReadUe();
            if (pocType == 0)
            {
                r.ReadUe();
            }
            else if (pocType == 1)
            {
                r.ReadBits(1); r.ReadSe(); r.ReadSe();
                var n = r.ReadUe();
                for (uint i = 0; i < n; i++) r.ReadSe();
            }
            r.ReadUe(); // max_num_ref_frames
            r.ReadBits(1);
            var wMbs = (int)r.ReadUe() + 1;
            var hMapUnits = (int)r.ReadUe() + 1;
            var frameMbsOnly = r.ReadBits(1) == 1;
            if (!frameMbsOnly) r.ReadBits(1);
            r.ReadBits(1); // direct_8x8_inference
            int cl = 0, cr = 0, ct = 0, cb = 0;
            if (r.ReadBits(1) == 1)
            {
                cl = (int)r.ReadUe(); cr = (int)r.ReadUe(); ct = (int)r.ReadUe(); cb = (int)r.ReadUe();
            }
            var cropUnitX = chroma is 1 or 2 ? 2 : 1;
            var cropUnitY = (chroma == 1 ? 2 : 1) * (frameMbsOnly ? 1 : 2);
            var width = wMbs * 16 - cropUnitX * (cl + cr);
            var height = (frameMbsOnly ? 1 : 2) * hMapUnits * 16 - cropUnitY * (ct + cb);
            info = new SpsInfo(width, height, profile, level, 0) { Color = ReadVuiColor(ref r) };
            return width > 0 && height > 0;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>The start of the VUI, up to the colour description (H.264 E.1.1). A VUI cut short still gives the size.</summary>
    private static YuvColorSpace ReadVuiColor(ref BitReader r)
    {
        try
        {
            if (r.ReadBits(1) == 0) return YuvColorSpace.Default; // vui_parameters_present_flag
            if (r.ReadBits(1) == 1 && r.ReadBits(8) == 255) r.ReadBits(32); // aspect_ratio_idc, Extended_SAR: sar_width, sar_height
            if (r.ReadBits(1) == 1) r.ReadBits(1); // overscan_appropriate_flag
            if (r.ReadBits(1) == 0) return YuvColorSpace.Default; // video_signal_type_present_flag
            r.ReadBits(3); // video_format
            var fullRange = r.ReadBits(1) == 1;
            int? matrix = null;
            if (r.ReadBits(1) == 1) // colour_description_present_flag
            {
                r.ReadBits(8); // colour_primaries
                r.ReadBits(8); // transfer_characteristics
                matrix = (int)r.ReadBits(8);
            }
            return YuvColorSpace.FromVui(matrix, fullRange);
        }
        catch (InvalidDataException)
        {
            return YuvColorSpace.Default;
        }
    }

    private static void SkipScalingList(ref BitReader r, int size)
    {
        int last = 8, next = 8;
        for (var j = 0; j < size; j++)
        {
            if (next != 0)
            {
                next = (last + r.ReadSe() + 256) % 256;
            }
            last = next == 0 ? last : next;
        }
    }

    internal static byte[] RemoveEmulationPrevention(ReadOnlySpan<byte> nal)
    {
        var o = new List<byte>(nal.Length);
        for (var i = 0; i < nal.Length; i++)
        {
            if (i >= 2 && nal[i] == 3 && nal[i - 1] == 0 && nal[i - 2] == 0) continue;
            o.Add(nal[i]);
        }
        return [.. o];
    }

    private ref struct BitReader(byte[] data)
    {
        private readonly byte[] _d = data;
        private int _pos;

        public uint ReadBits(int n)
        {
            uint v = 0;
            for (var i = 0; i < n; i++)
            {
                var byteIndex = _pos >> 3;
                if (byteIndex >= _d.Length) throw new InvalidDataException("SPS is truncated");
                v = (v << 1) | (uint)((_d[byteIndex] >> (7 - (_pos & 7))) & 1);
                _pos++;
            }
            return v;
        }

        public uint ReadUe()
        {
            var zeros = 0;
            while (ReadBits(1) == 0)
            {
                if (++zeros > 31) throw new InvalidDataException("bad exp-Golomb code");
            }
            return zeros == 0 ? 0 : (1u << zeros) - 1 + ReadBits(zeros);
        }

        public int ReadSe()
        {
            var k = ReadUe();
            return (k & 1) == 1 ? (int)((k + 1) / 2) : -(int)(k / 2);
        }
    }
}
