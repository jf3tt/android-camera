namespace AndroidCamera.Infrastructure.Tests;

/// <summary>
/// Writes H.264 by hand: Constrained Baseline pictures made only of I_PCM macroblocks, which carry their samples raw. The decoded
/// YCbCr is then known exactly, so a test can check the colour conversion alone, and the SPS can announce any VUI colour space.
/// </summary>
internal static class SyntheticH264
{
    /// <param name="vui">Null: no VUI. Otherwise the video signal type, with a colour description when <c>Matrix</c> is set.</param>
    public static byte[] Sps(int width, int height, (bool FullRange, int? Matrix)? vui)
    {
        var w = new BitWriter();
        w.Bits(66, 8); w.Bits(0xC0, 8); w.Bits(40, 8); // Constrained Baseline, level 4.0
        w.Ue(0);                     // seq_parameter_set_id
        w.Ue(0);                     // log2_max_frame_num_minus4
        w.Ue(2);                     // pic_order_cnt_type
        w.Ue(1);                     // max_num_ref_frames
        w.Bits(0, 1);                // gaps_in_frame_num_value_allowed_flag
        w.Ue((uint)(width / 16 - 1));
        w.Ue((uint)(height / 16 - 1));
        w.Bits(1, 1);                // frame_mbs_only_flag
        w.Bits(1, 1);                // direct_8x8_inference_flag
        w.Bits(0, 1);                // frame_cropping_flag
        w.Bits(1, 1);                // vui_parameters_present_flag
        w.Bits(0, 1);                // aspect_ratio_info_present_flag
        w.Bits(0, 1);                // overscan_info_present_flag
        if (vui is { } v)
        {
            w.Bits(1, 1); w.Bits(5, 3); w.Bits(v.FullRange ? 1u : 0u, 1);
            w.Bits(v.Matrix is null ? 0u : 1u, 1);
            if (v.Matrix is { } m) { w.Bits(m == 1 ? 1u : 6u, 8); w.Bits(m == 1 ? 1u : 6u, 8); w.Bits((uint)m, 8); }
        }
        else
        {
            w.Bits(0, 1);
        }
        w.Bits(0, 1);                // chroma_loc_info_present_flag
        w.Bits(0, 1);                // timing_info_present_flag
        w.Bits(0, 1); w.Bits(0, 1);  // nal/vcl hrd
        w.Bits(0, 1);                // pic_struct_present_flag
        w.Bits(1, 1);                // bitstream_restriction_flag: no reordering, so each picture comes out at once
        w.Bits(1, 1); w.Ue(0); w.Ue(0); w.Ue(16); w.Ue(16); w.Ue(0); w.Ue(1);
        w.Trailing();
        return Nal(0x67, w.ToBytes());
    }

    public static byte[] Pps()
    {
        var w = new BitWriter();
        w.Ue(0); w.Ue(0);            // pps id, sps id
        w.Bits(0, 1); w.Bits(0, 1);  // CAVLC, bottom_field_pic_order_in_frame_present
        w.Ue(0); w.Ue(0); w.Ue(0);   // slice groups, ref idx l0/l1
        w.Bits(0, 1); w.Bits(0, 2);  // weighted prediction
        w.Se(0); w.Se(0); w.Se(0);   // qp, qs, chroma qp offset
        w.Bits(1, 1);                // deblocking_filter_control_present_flag
        w.Bits(0, 1); w.Bits(0, 1);  // constrained intra, redundant_pic_cnt
        w.Trailing();
        return Nal(0x68, w.ToBytes());
    }

    /// <summary>An IDR picture of one flat colour.</summary>
    public static byte[] Idr(int width, int height, byte y, byte cb, byte cr, int idrPicId)
    {
        var w = new BitWriter();
        w.Ue(0);                     // first_mb_in_slice
        w.Ue(7);                     // slice_type: I, all slices
        w.Ue(0);                     // pps id
        w.Bits(0, 4);                // frame_num
        w.Ue((uint)(idrPicId & 0xFFFF));
        w.Bits(0, 1); w.Bits(0, 1);  // dec_ref_pic_marking: no_output_of_prior_pics, long_term_reference
        w.Se(0);                     // slice_qp_delta
        w.Ue(1);                     // disable_deblocking_filter_idc
        var mbs = width / 16 * (height / 16);
        for (var i = 0; i < mbs; i++)
        {
            w.Ue(25);                // mb_type I_PCM
            w.Align();
            for (var k = 0; k < 256; k++) w.Byte(y);
            for (var k = 0; k < 64; k++) w.Byte(cb);
            for (var k = 0; k < 64; k++) w.Byte(cr);
        }
        w.Trailing();
        return Nal(0x65, w.ToBytes());
    }

    /// <summary>Start code, header, then the payload with emulation prevention bytes.</summary>
    private static byte[] Nal(byte header, byte[] rbsp)
    {
        var o = new List<byte>(rbsp.Length + rbsp.Length / 64 + 8) { 0, 0, 0, 1, header };
        var zeros = 0;
        foreach (var b in rbsp)
        {
            if (zeros >= 2 && b <= 3) { o.Add(3); zeros = 0; }
            o.Add(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return [.. o];
    }

    private sealed class BitWriter
    {
        private readonly List<byte> _bytes = [];
        private int _current, _count;

        public void Bits(uint v, int n)
        {
            for (var i = n - 1; i >= 0; i--)
            {
                _current = (_current << 1) | (int)((v >> i) & 1);
                if (++_count == 8) { _bytes.Add((byte)_current); _current = 0; _count = 0; }
            }
        }

        public void Byte(byte b) => Bits(b, 8);
        public void Ue(uint v)
        {
            var x = v + 1;
            var len = 32 - System.Numerics.BitOperations.LeadingZeroCount(x);
            Bits(0, len - 1);
            Bits(x, len);
        }
        public void Se(int v) => Ue(v <= 0 ? (uint)(-2 * v) : (uint)(2 * v - 1));
        public void Align() { while (_count != 0) Bits(0, 1); }
        public void Trailing() { Bits(1, 1); Align(); }
        public byte[] ToBytes() => [.. _bytes];
    }
}
