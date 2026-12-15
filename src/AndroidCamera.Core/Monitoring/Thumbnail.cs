namespace AndroidCamera.Core;

/// <summary>A reduced BGR24 copy of a frame for the preview.</summary>
public sealed class Thumbnail(byte[] pixels, int width, int height)
{
    /// <summary>The preview is bounded to about the size it is shown at in the window.</summary>
    public const int MaxWidth = 960;

    public byte[] Pixels { get; } = pixels;
    public int Width { get; } = width;
    public int Height { get; } = height;

    public static int Scale(int width) => Math.Max(1, (width + MaxWidth - 1) / MaxWidth);

    /// <summary>
    /// Reduces a BGR24 frame by averaging f×f blocks. Averaging, unlike picking
    /// every f-th pixel, smooths sensor noise and edges instead of turning them into grain.
    /// </summary>
    public static Thumbnail Create(ReadOnlySpan<byte> frame, int w, int h)
    {
        var f = Scale(w);
        int tw = w / f, th = h / f;
        var pix = new byte[tw * th * 3];
        if (f == 2)
        {
            Halve(frame, pix, w, tw, th);
            return new Thumbnail(pix, tw, th);
        }
        var area = f * f;
        for (var y = 0; y < th; y++)
        {
            for (var x = 0; x < tw; x++)
            {
                int b = 0, g = 0, r = 0;
                for (var dy = 0; dy < f; dy++)
                {
                    var row = frame[(3 * ((y * f + dy) * w + x * f))..];
                    for (var dx = 0; dx < 3 * f; dx += 3)
                    {
                        b += row[dx];
                        g += row[dx + 1];
                        r += row[dx + 2];
                    }
                }
                var o = 3 * (y * tw + x);
                pix[o] = (byte)(b / area);
                pix[o + 1] = (byte)(g / area);
                pix[o + 2] = (byte)(r / area);
            }
        }
        return new Thumbnail(pix, tw, th);
    }

    /// <summary>The common 2×2 case (720p and 1080p) with plain row slices.</summary>
    private static void Halve(ReadOnlySpan<byte> frame, byte[] output, int w, int tw, int th)
    {
        var stride = 3 * w;
        for (var y = 0; y < th; y++)
        {
            var top = frame.Slice(2 * y * stride, stride);
            var bot = frame.Slice((2 * y + 1) * stride, stride);
            var dst = output.AsSpan(3 * y * tw, 3 * tw);
            for (int x = 0, i = 0; x < dst.Length; x += 3, i += 6)
            {
                dst[x] = (byte)((top[i] + top[i + 3] + bot[i] + bot[i + 3] + 2) >> 2);
                dst[x + 1] = (byte)((top[i + 1] + top[i + 4] + bot[i + 1] + bot[i + 4] + 2) >> 2);
                dst[x + 2] = (byte)((top[i + 2] + top[i + 5] + bot[i + 2] + bot[i + 5] + 2) >> 2);
            }
        }
    }

    /// <summary>Converts to BGRA32 (opaque) for a WriteableBitmap.</summary>
    public void CopyToBgra(Span<byte> destination)
    {
        for (int i = 0, j = 0; i < Pixels.Length; i += 3, j += 4)
        {
            destination[j] = Pixels[i];
            destination[j + 1] = Pixels[i + 1];
            destination[j + 2] = Pixels[i + 2];
            destination[j + 3] = 255;
        }
    }
}
