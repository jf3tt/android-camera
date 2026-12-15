namespace AndroidCamera.Core.Video;

/// <summary>
/// Converts decoded NV12 pictures to the BGR24 frames the virtual camera takes, on the CPU: crop (zoom), scale to fit with
/// letterboxing, mirror, brightness, contrast and saturation. Used when the GPU path is unavailable; BT.601 limited range
/// unless told otherwise, like ffmpeg for untagged streams.
/// </summary>
public sealed class Nv12Converter
{
    private readonly int _outW, _outH;
    private int _lastSrcW, _lastSrcH;
    private PictureSettings _lastSettings;
    private int[] _xMap = [];

    public Nv12Converter(int outputWidth, int outputHeight)
    {
        _outW = outputWidth;
        _outH = outputHeight;
    }

    /// <param name="y">Luma plane.</param>
    /// <param name="uv">Interleaved chroma plane (half height).</param>
    /// <param name="bgr24">Destination of <c>outputWidth × outputHeight × 3</c> bytes.</param>
    public void Convert(ReadOnlyMemory<byte> y, int yStride, ReadOnlyMemory<byte> uv, int uvStride, int srcWidth, int srcHeight,
        PictureSettings settings, bool bt709, Memory<byte> bgr24)
    {
        if (bgr24.Length < _outW * _outH * 3) throw new ArgumentException("destination is too small", nameof(bgr24));
        bgr24.Span[..(_outW * _outH * 3)].Clear();

        var crop = settings.CropRect(srcWidth, srcHeight);
        var dest = PictureSettings.Letterbox(crop.Width, crop.Height, _outW, _outH);
        if (_lastSrcW != srcWidth || _lastSrcH != srcHeight || _lastSettings != settings || _xMap.Length != dest.Width)
        {
            _xMap = new int[dest.Width];
            for (var dx = 0; dx < dest.Width; dx++)
            {
                var sx = (int)((dx + 0.5) * crop.Width / dest.Width);
                sx = Math.Clamp(sx, 0, crop.Width - 1);
                _xMap[dx] = crop.X + (settings.Mirror ? crop.Width - 1 - sx : sx);
            }
            (_lastSrcW, _lastSrcH, _lastSettings) = (srcWidth, srcHeight, settings);
        }

        // Fixed-point coefficients (16.16).
        int cY = 76309, cRv, cGu, cGv, cBu;
        if (bt709) { cRv = 117489; cGu = 13975; cGv = 34925; cBu = 138438; }
        else { cRv = 104597; cGu = 25675; cGv = 53279; cBu = 132201; }

        var adjust = settings.HasColorAdjustment;
        double contrast = settings.Contrast / 100.0, brightness = settings.Light / 100.0, saturation = settings.Color / 100.0;
        var xMap = _xMap;
        var outW = _outW;

        Parallel.For(0, dest.Height, dy =>
        {
            var sy = Math.Clamp((int)((dy + 0.5) * crop.Height / dest.Height), 0, crop.Height - 1) + crop.Y;
            var yRow = sy * yStride;
            var uvRow = (sy >> 1) * uvStride;
            var o = ((dest.Y + dy) * outW + dest.X) * 3;
            var ys = y.Span;
            var uvs = uv.Span;
            var dst = bgr24.Span;
            for (var dx = 0; dx < dest.Width; dx++, o += 3)
            {
                var sx = xMap[dx];
                var yy = ys[yRow + sx] - 16;
                var ui = uvRow + (sx & ~1);
                int u = uvs[ui] - 128, v = uvs[ui + 1] - 128;
                var yc = cY * yy;
                var r = (yc + cRv * v) >> 16;
                var g = (yc - cGu * u - cGv * v) >> 16;
                var b = (yc + cBu * u) >> 16;
                if (adjust)
                {
                    double rf = r / 255.0, gf = g / 255.0, bf = b / 255.0;
                    var gray = 0.299 * rf + 0.587 * gf + 0.114 * bf;
                    rf = gray + (rf - gray) * saturation;
                    gf = gray + (gf - gray) * saturation;
                    bf = gray + (bf - gray) * saturation;
                    r = (int)(((rf - 0.5) * contrast + 0.5 + brightness) * 255.0 + 0.5);
                    g = (int)(((gf - 0.5) * contrast + 0.5 + brightness) * 255.0 + 0.5);
                    b = (int)(((bf - 0.5) * contrast + 0.5 + brightness) * 255.0 + 0.5);
                }
                dst[o] = (byte)Math.Clamp(b, 0, 255);
                dst[o + 1] = (byte)Math.Clamp(g, 0, 255);
                dst[o + 2] = (byte)Math.Clamp(r, 0, 255);
            }
        });
    }
}
