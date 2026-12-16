using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AndroidCamera.Core.Video;

/// <summary>
/// Produces a smooth Gaussian-like background blur (3-pass separable box blur at a modest power-of-2 working scale),
/// then upsamples and alpha-composites with the sharp foreground row by row. Owned by the frame thread.
/// </summary>
internal sealed class BlurCompositor
{
    private const int ScaleShift = 20;
    private const int ScaleHalf = 1 << (ScaleShift - 1);

    private readonly FrameSize _size;
    private readonly byte[] _output;
    private readonly byte[] _blurRow;
    private byte[] _workA = [];
    private byte[] _workB = [];
    private int[] _colSum = [];
    private BilinearScale? _scale;
    private int _scaleFactor;
    private int _workWidth, _workHeight;

    public BlurCompositor(FrameSize size)
    {
        if (size.Width <= 0 || size.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(size), "Frame size dimensions must be positive.");
        _size = size;
        _output = new byte[checked(size.Width * size.Height * 3)];
        _blurRow = new byte[checked(size.Width * 3)];
    }

    public byte[] Apply(ReadOnlySpan<byte> frame, ReadOnlySpan<byte> foreground, int strength)
    {
        int expectedPixels = _size.Width * _size.Height;
        if (frame.Length != expectedPixels * 3)
            throw new ArgumentException($"Expected BGR24 frame of {expectedPixels * 3} bytes, got {frame.Length}.", nameof(frame));
        if (foreground.Length != expectedPixels)
            throw new ArgumentException($"Expected mask of {expectedPixels} bytes, got {foreground.Length}.", nameof(foreground));

        var (scaleFactor, r0, r1, r2) = Plan(strength);
        EnsureWorkingBuffers(scaleFactor);

        if (scaleFactor == 1)
            frame.CopyTo(_workA);
        else
            Downsample(frame, _workA, _size.Width, _size.Height, _workWidth, _workHeight, scaleFactor);

        // Three separable box passes approximate a C2 Gaussian filter so no grid or Mach-band artifacts survive upsampling.
        BoxPass(r0);
        BoxPass(r1);
        BoxPass(r2);

        if (scaleFactor == 1)
            CompositeFull(frame, _workA, foreground, _output);
        else
            _scale!.ResizeAndCompositeBgr(_workA, frame, foreground, _output, _blurRow);

        return _output;
    }

    private (int ScaleFactor, int R0, int R1, int R2) Plan(int strength)
    {
        int clamped = Math.Clamp(strength, 1, 100);
        int longEdge = Math.Max(_size.Width, _size.Height);
        // Resolution-independent sigma: subtle bokeh at 1 (~0.15% of long edge) up to heavy blur at 100 (~1.85%).
        // Floor at 1.42 so even tiny frames get a smooth 3-pass blur instead of a single box pass.
        double sigma = Math.Max(1.42, longEdge * (0.0015 + 0.0170 * (clamped - 1) / 99.0));
        // Keep sigma in the working buffer >= ~2.5 px for 4x and >= ~1.5 px for 2x so bilinear upsampling stays artifact-free.
        int scaleFactor = sigma >= 10.0 && _size.Width >= 16 && _size.Height >= 16 ? 4
            : sigma >= 3.0 && _size.Width >= 8 && _size.Height >= 8 ? 2
            : 1;
        var (r0, r1, r2) = BoxRadii(sigma / scaleFactor);
        return (scaleFactor, r0, r1, r2);
    }

    /// <summary>Kovesi's 3-pass box radii whose combined variance matches a Gaussian of standard deviation <paramref name="sigma"/>.</summary>
    internal static (int R0, int R1, int R2) BoxRadii(double sigma)
    {
        if (sigma <= 0.0) return (0, 0, 0);
        double ideal = Math.Sqrt(4.0 * sigma * sigma + 1.0);
        int wl = (int)Math.Floor(ideal);
        if ((wl & 1) == 0) wl--;
        if (wl < 1) wl = 1;
        int wu = wl + 2;
        double mIdeal = (12.0 * sigma * sigma - 3.0 * wl * wl - 12.0 * wl - 9.0) / (-4.0 * wl - 4.0);
        int m = Math.Clamp((int)Math.Round(mIdeal), 0, 3);
        int rl = (wl - 1) / 2, ru = (wu - 1) / 2;
        return (m > 0 ? rl : ru, m > 1 ? rl : ru, m > 2 ? rl : ru);
    }

    private void EnsureWorkingBuffers(int scaleFactor)
    {
        if (_scaleFactor == scaleFactor) return;
        _scaleFactor = scaleFactor;
        _workWidth = Math.Max(1, (_size.Width + scaleFactor - 1) / scaleFactor);
        _workHeight = Math.Max(1, (_size.Height + scaleFactor - 1) / scaleFactor);
        int bytes = checked(_workWidth * _workHeight * 3);
        _workA = new byte[bytes];
        _workB = new byte[bytes];
        _colSum = new int[_workWidth * 3];
        _scale = scaleFactor > 1 ? new BilinearScale(_workWidth, _workHeight, _size.Width, _size.Height) : null;
    }

    private void BoxPass(int radius)
    {
        if (radius <= 0) return;
        BoxBlurHorizontal(_workA, _workB, _workWidth, _workHeight, radius);
        BoxBlurVertical(_workB, _workA, _colSum, _workWidth, _workHeight, radius);
    }

    private static void Downsample(ReadOnlySpan<byte> src, Span<byte> dst, int srcW, int srcH, int dstW, int dstH, int factor)
    {
        if (factor == 4 && dstW * 4 == srcW && dstH * 4 == srcH)
        {
            Downsample4x4(src, dst, srcW, dstW, dstH);
            return;
        }
        if (factor == 2 && dstW * 2 == srcW && dstH * 2 == srcH)
        {
            Downsample2x2(src, dst, srcW, dstW, dstH);
            return;
        }
        DownsampleGeneral(src, dst, srcW, srcH, dstW, dstH);
    }

    private static void Downsample4x4(ReadOnlySpan<byte> src, Span<byte> dst, int srcW, int dstW, int dstH)
    {
        int srcStride = srcW * 3, dstStride = dstW * 3;
        ref byte srcBase = ref MemoryMarshal.GetReference(src);
        ref byte dstBase = ref MemoryMarshal.GetReference(dst);
        for (int y = 0; y < dstH; y++)
        {
            int rowBase = y * 4 * srcStride;
            ref byte r0 = ref Unsafe.Add(ref srcBase, rowBase);
            ref byte r1 = ref Unsafe.Add(ref srcBase, rowBase + srcStride);
            ref byte r2 = ref Unsafe.Add(ref srcBase, rowBase + 2 * srcStride);
            ref byte r3 = ref Unsafe.Add(ref srcBase, rowBase + 3 * srcStride);
            ref byte d = ref Unsafe.Add(ref dstBase, y * dstStride);
            for (int x = 0, sx = 0, dx = 0; x < dstW; x++, sx += 12, dx += 3)
            {
                int b = Unsafe.Add(ref r0, sx) + Unsafe.Add(ref r0, sx + 3) + Unsafe.Add(ref r0, sx + 6) + Unsafe.Add(ref r0, sx + 9)
                      + Unsafe.Add(ref r1, sx) + Unsafe.Add(ref r1, sx + 3) + Unsafe.Add(ref r1, sx + 6) + Unsafe.Add(ref r1, sx + 9)
                      + Unsafe.Add(ref r2, sx) + Unsafe.Add(ref r2, sx + 3) + Unsafe.Add(ref r2, sx + 6) + Unsafe.Add(ref r2, sx + 9)
                      + Unsafe.Add(ref r3, sx) + Unsafe.Add(ref r3, sx + 3) + Unsafe.Add(ref r3, sx + 6) + Unsafe.Add(ref r3, sx + 9);
                int g = Unsafe.Add(ref r0, sx + 1) + Unsafe.Add(ref r0, sx + 4) + Unsafe.Add(ref r0, sx + 7) + Unsafe.Add(ref r0, sx + 10)
                      + Unsafe.Add(ref r1, sx + 1) + Unsafe.Add(ref r1, sx + 4) + Unsafe.Add(ref r1, sx + 7) + Unsafe.Add(ref r1, sx + 10)
                      + Unsafe.Add(ref r2, sx + 1) + Unsafe.Add(ref r2, sx + 4) + Unsafe.Add(ref r2, sx + 7) + Unsafe.Add(ref r2, sx + 10)
                      + Unsafe.Add(ref r3, sx + 1) + Unsafe.Add(ref r3, sx + 4) + Unsafe.Add(ref r3, sx + 7) + Unsafe.Add(ref r3, sx + 10);
                int r = Unsafe.Add(ref r0, sx + 2) + Unsafe.Add(ref r0, sx + 5) + Unsafe.Add(ref r0, sx + 8) + Unsafe.Add(ref r0, sx + 11)
                      + Unsafe.Add(ref r1, sx + 2) + Unsafe.Add(ref r1, sx + 5) + Unsafe.Add(ref r1, sx + 8) + Unsafe.Add(ref r1, sx + 11)
                      + Unsafe.Add(ref r2, sx + 2) + Unsafe.Add(ref r2, sx + 5) + Unsafe.Add(ref r2, sx + 8) + Unsafe.Add(ref r2, sx + 11)
                      + Unsafe.Add(ref r3, sx + 2) + Unsafe.Add(ref r3, sx + 5) + Unsafe.Add(ref r3, sx + 8) + Unsafe.Add(ref r3, sx + 11);
                Unsafe.Add(ref d, dx) = (byte)((b + 8) >> 4);
                Unsafe.Add(ref d, dx + 1) = (byte)((g + 8) >> 4);
                Unsafe.Add(ref d, dx + 2) = (byte)((r + 8) >> 4);
            }
        }
    }

    private static void Downsample2x2(ReadOnlySpan<byte> src, Span<byte> dst, int srcW, int dstW, int dstH)
    {
        int srcStride = srcW * 3, dstStride = dstW * 3;
        ref byte srcBase = ref MemoryMarshal.GetReference(src);
        ref byte dstBase = ref MemoryMarshal.GetReference(dst);
        for (int y = 0; y < dstH; y++)
        {
            int rowBase = y * 2 * srcStride;
            ref byte r0 = ref Unsafe.Add(ref srcBase, rowBase);
            ref byte r1 = ref Unsafe.Add(ref srcBase, rowBase + srcStride);
            ref byte d = ref Unsafe.Add(ref dstBase, y * dstStride);
            for (int x = 0, sx = 0, dx = 0; x < dstW; x++, sx += 6, dx += 3)
            {
                int b = Unsafe.Add(ref r0, sx) + Unsafe.Add(ref r0, sx + 3) + Unsafe.Add(ref r1, sx) + Unsafe.Add(ref r1, sx + 3);
                int g = Unsafe.Add(ref r0, sx + 1) + Unsafe.Add(ref r0, sx + 4) + Unsafe.Add(ref r1, sx + 1) + Unsafe.Add(ref r1, sx + 4);
                int r = Unsafe.Add(ref r0, sx + 2) + Unsafe.Add(ref r0, sx + 5) + Unsafe.Add(ref r1, sx + 2) + Unsafe.Add(ref r1, sx + 5);
                Unsafe.Add(ref d, dx) = (byte)((b + 2) >> 2);
                Unsafe.Add(ref d, dx + 1) = (byte)((g + 2) >> 2);
                Unsafe.Add(ref d, dx + 2) = (byte)((r + 2) >> 2);
            }
        }
    }

    private static void DownsampleGeneral(ReadOnlySpan<byte> src, Span<byte> dst, int srcW, int srcH, int dstW, int dstH)
    {
        for (int y = 0; y < dstH; y++)
        {
            int top = (int)((long)y * srcH / dstH), bottom = Math.Max(top + 1, (int)((long)(y + 1) * srcH / dstH));
            for (int x = 0; x < dstW; x++)
            {
                int left = (int)((long)x * srcW / dstW), right = Math.Max(left + 1, (int)((long)(x + 1) * srcW / dstW));
                int b = 0, g = 0, r = 0;
                for (int row = top; row < bottom; row++)
                {
                    var pixels = src.Slice(3 * (row * srcW + left), 3 * (right - left));
                    for (int i = 0; i < pixels.Length; i += 3)
                    {
                        b += pixels[i];
                        g += pixels[i + 1];
                        r += pixels[i + 2];
                    }
                }
                int area = (bottom - top) * (right - left);
                int half = area >> 1;
                int offset = 3 * (y * dstW + x);
                dst[offset] = (byte)((b + half) / area);
                dst[offset + 1] = (byte)((g + half) / area);
                dst[offset + 2] = (byte)((r + half) / area);
            }
        }
    }

    private static void BoxBlurHorizontal(byte[] src, byte[] dst, int w, int h, int radius)
    {
        if (w <= 1)
        {
            src.AsSpan(0, w * h * 3).CopyTo(dst);
            return;
        }
        int win = 2 * radius + 1;
        int recip = (int)(((1L << ScaleShift) + win / 2) / win);
        int stride = w * 3;
        int last = (w - 1) * 3;
        ref byte srcBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(dst);

        for (int y = 0; y < h; y++)
        {
            ref byte s = ref Unsafe.Add(ref srcBase, y * stride);
            ref byte d = ref Unsafe.Add(ref dstBase, y * stride);
            int sumB = s * (radius + 1);
            int sumG = Unsafe.Add(ref s, 1) * (radius + 1);
            int sumR = Unsafe.Add(ref s, 2) * (radius + 1);
            for (int k = 1; k <= radius; k++)
            {
                int idx = Math.Min(k, w - 1) * 3;
                sumB += Unsafe.Add(ref s, idx);
                sumG += Unsafe.Add(ref s, idx + 1);
                sumR += Unsafe.Add(ref s, idx + 2);
            }

            if (w > win)
            {
                int firstB = s, firstG = Unsafe.Add(ref s, 1), firstR = Unsafe.Add(ref s, 2);
                int lastB = Unsafe.Add(ref s, last), lastG = Unsafe.Add(ref s, last + 1), lastR = Unsafe.Add(ref s, last + 2);

                int x = 0, dstOff = 0, addOff = (radius + 1) * 3;
                for (; x <= radius; x++, dstOff += 3, addOff += 3)
                {
                    Unsafe.Add(ref d, dstOff) = (byte)((sumB * recip + ScaleHalf) >> ScaleShift);
                    Unsafe.Add(ref d, dstOff + 1) = (byte)((sumG * recip + ScaleHalf) >> ScaleShift);
                    Unsafe.Add(ref d, dstOff + 2) = (byte)((sumR * recip + ScaleHalf) >> ScaleShift);
                    sumB += Unsafe.Add(ref s, addOff) - firstB;
                    sumG += Unsafe.Add(ref s, addOff + 1) - firstG;
                    sumR += Unsafe.Add(ref s, addOff + 2) - firstR;
                }

                int subOff = 3;
                int rightStart = w - 1 - radius;
                for (; x < rightStart; x++, dstOff += 3, addOff += 3, subOff += 3)
                {
                    Unsafe.Add(ref d, dstOff) = (byte)((sumB * recip + ScaleHalf) >> ScaleShift);
                    Unsafe.Add(ref d, dstOff + 1) = (byte)((sumG * recip + ScaleHalf) >> ScaleShift);
                    Unsafe.Add(ref d, dstOff + 2) = (byte)((sumR * recip + ScaleHalf) >> ScaleShift);
                    sumB += Unsafe.Add(ref s, addOff) - Unsafe.Add(ref s, subOff);
                    sumG += Unsafe.Add(ref s, addOff + 1) - Unsafe.Add(ref s, subOff + 1);
                    sumR += Unsafe.Add(ref s, addOff + 2) - Unsafe.Add(ref s, subOff + 2);
                }

                for (; x < w; x++, dstOff += 3, subOff += 3)
                {
                    Unsafe.Add(ref d, dstOff) = (byte)((sumB * recip + ScaleHalf) >> ScaleShift);
                    Unsafe.Add(ref d, dstOff + 1) = (byte)((sumG * recip + ScaleHalf) >> ScaleShift);
                    Unsafe.Add(ref d, dstOff + 2) = (byte)((sumR * recip + ScaleHalf) >> ScaleShift);
                    sumB += lastB - Unsafe.Add(ref s, subOff);
                    sumG += lastG - Unsafe.Add(ref s, subOff + 1);
                    sumR += lastR - Unsafe.Add(ref s, subOff + 2);
                }
            }
            else
            {
                for (int x = 0, dstOff = 0; x < w; x++, dstOff += 3)
                {
                    Unsafe.Add(ref d, dstOff) = (byte)((sumB * recip + ScaleHalf) >> ScaleShift);
                    Unsafe.Add(ref d, dstOff + 1) = (byte)((sumG * recip + ScaleHalf) >> ScaleShift);
                    Unsafe.Add(ref d, dstOff + 2) = (byte)((sumR * recip + ScaleHalf) >> ScaleShift);
                    int addOff = Math.Min(x + 1 + radius, w - 1) * 3;
                    int subOff = Math.Max(x - radius, 0) * 3;
                    sumB += Unsafe.Add(ref s, addOff) - Unsafe.Add(ref s, subOff);
                    sumG += Unsafe.Add(ref s, addOff + 1) - Unsafe.Add(ref s, subOff + 1);
                    sumR += Unsafe.Add(ref s, addOff + 2) - Unsafe.Add(ref s, subOff + 2);
                }
            }
        }
    }

    private static void BoxBlurVertical(byte[] src, byte[] dst, int[] colSum, int w, int h, int radius)
    {
        int stride = w * 3;
        if (h <= 1)
        {
            src.AsSpan(0, stride).CopyTo(dst);
            return;
        }
        int win = 2 * radius + 1;
        int recip = (int)(((1L << ScaleShift) + win / 2) / win);
        ref byte srcBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(dst);
        ref int sumBase = ref MemoryMarshal.GetArrayDataReference(colSum);

        int initWeight = radius + 1;
        for (int i = 0; i < stride; i++)
            Unsafe.Add(ref sumBase, i) = Unsafe.Add(ref srcBase, i) * initWeight;
        for (int k = 1; k <= radius; k++)
        {
            ref byte row = ref Unsafe.Add(ref srcBase, Math.Min(k, h - 1) * stride);
            for (int i = 0; i < stride; i++)
                Unsafe.Add(ref sumBase, i) += Unsafe.Add(ref row, i);
        }

        for (int y = 0; y < h; y++)
        {
            WriteScaledRow(ref sumBase, ref Unsafe.Add(ref dstBase, y * stride), stride, recip);
            if (y + 1 < h)
            {
                ref byte addRow = ref Unsafe.Add(ref srcBase, Math.Min(y + 1 + radius, h - 1) * stride);
                ref byte subRow = ref Unsafe.Add(ref srcBase, Math.Max(y - radius, 0) * stride);
                UpdateColumnSums(ref sumBase, ref addRow, ref subRow, stride);
            }
        }
    }

    private static void WriteScaledRow(ref int sum, ref byte dst, int count, int recip)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            int lanes = Vector<int>.Count, block = 4 * lanes;
            var vRecip = new Vector<int>(recip);
            var vHalf = new Vector<int>(ScaleHalf);
            for (; i + block <= count; i += block)
            {
                var a = ScaleChunk(ref Unsafe.Add(ref sum, i), vRecip, vHalf);
                var b = ScaleChunk(ref Unsafe.Add(ref sum, i + lanes), vRecip, vHalf);
                var c = ScaleChunk(ref Unsafe.Add(ref sum, i + 2 * lanes), vRecip, vHalf);
                var d = ScaleChunk(ref Unsafe.Add(ref sum, i + 3 * lanes), vRecip, vHalf);
                var bytes = Vector.Narrow(
                    Vector.Narrow(Vector.AsVectorUInt32(a), Vector.AsVectorUInt32(b)),
                    Vector.Narrow(Vector.AsVectorUInt32(c), Vector.AsVectorUInt32(d)));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, i), bytes);
            }
        }
        for (; i < count; i++)
            Unsafe.Add(ref dst, i) = (byte)((Unsafe.Add(ref sum, i) * recip + ScaleHalf) >> ScaleShift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<int> ScaleChunk(ref int sum, Vector<int> recip, Vector<int> half)
    {
        var v = Unsafe.ReadUnaligned<Vector<int>>(ref Unsafe.As<int, byte>(ref sum));
        return Vector.ShiftRightLogical(v * recip + half, ScaleShift);
    }

    private static void UpdateColumnSums(ref int sum, ref byte add, ref byte sub, int count)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            int lanes = Vector<int>.Count, block = Vector<byte>.Count;
            for (; i + block <= count; i += block)
            {
                var vAdd = Unsafe.ReadUnaligned<Vector<byte>>(ref Unsafe.Add(ref add, i));
                var vSub = Unsafe.ReadUnaligned<Vector<byte>>(ref Unsafe.Add(ref sub, i));
                Vector.Widen(vAdd, out var aLo, out var aHi);
                Vector.Widen(vSub, out var sLo, out var sHi);
                Vector.Widen(aLo, out var a0, out var a1);
                Vector.Widen(aHi, out var a2, out var a3);
                Vector.Widen(sLo, out var s0, out var s1);
                Vector.Widen(sHi, out var s2, out var s3);
                AddDelta(ref Unsafe.Add(ref sum, i), Vector.AsVectorInt32(a0) - Vector.AsVectorInt32(s0));
                AddDelta(ref Unsafe.Add(ref sum, i + lanes), Vector.AsVectorInt32(a1) - Vector.AsVectorInt32(s1));
                AddDelta(ref Unsafe.Add(ref sum, i + 2 * lanes), Vector.AsVectorInt32(a2) - Vector.AsVectorInt32(s2));
                AddDelta(ref Unsafe.Add(ref sum, i + 3 * lanes), Vector.AsVectorInt32(a3) - Vector.AsVectorInt32(s3));
            }
        }
        for (; i < count; i++)
            Unsafe.Add(ref sum, i) += Unsafe.Add(ref add, i) - Unsafe.Add(ref sub, i);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddDelta(ref int sum, Vector<int> delta)
    {
        ref byte target = ref Unsafe.As<int, byte>(ref sum);
        var current = Unsafe.ReadUnaligned<Vector<int>>(ref target);
        Unsafe.WriteUnaligned(ref target, current + delta);
    }

    private static void CompositeFull(ReadOnlySpan<byte> frame, ReadOnlySpan<byte> blurred, ReadOnlySpan<byte> foreground, Span<byte> output)
    {
        CompositeRow(
            ref MemoryMarshal.GetReference(frame),
            ref MemoryMarshal.GetReference(blurred),
            ref MemoryMarshal.GetReference(foreground),
            ref MemoryMarshal.GetReference(output),
            foreground.Length);
    }

    internal static void CompositeRow(ref byte frame, ref byte blurred, ref byte mask, ref byte output, int pixels)
    {
        int p = 0, c = 0;
        for (; p + 8 <= pixels; p += 8, c += 24)
        {
            ulong m8 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref mask, p));
            if (m8 == 0UL)
            {
                Copy24(ref Unsafe.Add(ref blurred, c), ref Unsafe.Add(ref output, c));
                continue;
            }
            if (m8 == ulong.MaxValue)
            {
                Copy24(ref Unsafe.Add(ref frame, c), ref Unsafe.Add(ref output, c));
                continue;
            }
            BlendPixels(ref Unsafe.Add(ref frame, c), ref Unsafe.Add(ref blurred, c), ref Unsafe.Add(ref mask, p), ref Unsafe.Add(ref output, c), 8);
        }
        if (p < pixels)
            BlendPixels(ref Unsafe.Add(ref frame, c), ref Unsafe.Add(ref blurred, c), ref Unsafe.Add(ref mask, p), ref Unsafe.Add(ref output, c), pixels - p);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Copy24(ref byte src, ref byte dst)
    {
        Unsafe.WriteUnaligned(ref dst, Unsafe.ReadUnaligned<ulong>(ref src));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 8), Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, 8)));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 16), Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, 16)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendPixels(ref byte frame, ref byte blurred, ref byte mask, ref byte output, int count)
    {
        for (int i = 0, c = 0; i < count; i++, c += 3)
        {
            int a = Unsafe.Add(ref mask, i);
            if (a == 0)
            {
                Unsafe.Add(ref output, c) = Unsafe.Add(ref blurred, c);
                Unsafe.Add(ref output, c + 1) = Unsafe.Add(ref blurred, c + 1);
                Unsafe.Add(ref output, c + 2) = Unsafe.Add(ref blurred, c + 2);
            }
            else if (a == 255)
            {
                Unsafe.Add(ref output, c) = Unsafe.Add(ref frame, c);
                Unsafe.Add(ref output, c + 1) = Unsafe.Add(ref frame, c + 1);
                Unsafe.Add(ref output, c + 2) = Unsafe.Add(ref frame, c + 2);
            }
            else
            {
                int inv = 255 - a;
                int b = Unsafe.Add(ref frame, c) * a + Unsafe.Add(ref blurred, c) * inv + 127;
                int g = Unsafe.Add(ref frame, c + 1) * a + Unsafe.Add(ref blurred, c + 1) * inv + 127;
                int r = Unsafe.Add(ref frame, c + 2) * a + Unsafe.Add(ref blurred, c + 2) * inv + 127;
                // Bit-exact for / 255 across 0..65534.
                Unsafe.Add(ref output, c) = (byte)((b + 1 + (b >> 8)) >> 8);
                Unsafe.Add(ref output, c + 1) = (byte)((g + 1 + (g >> 8)) >> 8);
                Unsafe.Add(ref output, c + 2) = (byte)((r + 1 + (r >> 8)) >> 8);
            }
        }
    }
}

/// <summary>Pixel-centred, fixed-point bilinear interpolation with 8-bit intermediate horizontal precision and SIMD vertical blending.</summary>
internal sealed class BilinearScale
{
    private readonly int _width, _height, _outputWidth, _outputHeight;
    private readonly Sample[] _xs;
    private readonly Sample[] _ys;
    private int[] _top, _bottom;

    public BilinearScale(int width, int height, int outputWidth, int outputHeight)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        if (outputWidth <= 0) throw new ArgumentOutOfRangeException(nameof(outputWidth));
        if (outputHeight <= 0) throw new ArgumentOutOfRangeException(nameof(outputHeight));
        _width = width;
        _height = height;
        _outputWidth = outputWidth;
        _outputHeight = outputHeight;
        _xs = Axis(width, outputWidth);
        _ys = Axis(height, outputHeight);
        _top = new int[outputWidth * 3];
        _bottom = new int[outputWidth * 3];
    }

    private readonly record struct Sample(int First, int Second, int Fraction);

    private static Sample[] Axis(int input, int output)
    {
        var samples = new Sample[output];
        for (int i = 0; i < output; i++)
        {
            double pos = Math.Clamp((i + 0.5) * input / output - 0.5, 0, input - 1);
            int first = (int)pos;
            int fraction = (int)Math.Round((pos - first) * 256);
            if (fraction >= 256)
            {
                first = Math.Min(first + 1, input - 1);
                fraction = 0;
            }
            samples[i] = new(first, Math.Min(first + 1, input - 1), fraction);
        }
        return samples;
    }

    public void Resize(ReadOnlySpan<byte> input, Span<byte> output, int channels)
    {
        if (channels is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(channels));
        int expectedIn = _width * _height * channels;
        int expectedOut = _outputWidth * _outputHeight * channels;
        if (input.Length < expectedIn) throw new ArgumentException($"Expected at least {expectedIn} input bytes, got {input.Length}.", nameof(input));
        if (output.Length < expectedOut) throw new ArgumentException($"Expected at least {expectedOut} output bytes, got {output.Length}.", nameof(output));

        int upperRow = -1, lowerRow = -1, inStride = _width * channels, outStride = _outputWidth * channels;
        ref byte outBase = ref MemoryMarshal.GetReference(output);
        for (int y = 0; y < _ys.Length; y++)
        {
            var row = _ys[y];
            EnsureRows(input, row.First, row.Second, channels, inStride, ref upperRow, ref lowerRow);
            Vertical(ref Unsafe.Add(ref outBase, y * outStride), outStride, row.Fraction);
        }
    }

    /// <summary>Upsamples BGR24 <paramref name="input"/> and alpha-composites with <paramref name="frame"/> row by row in L1 cache.</summary>
    public void ResizeAndCompositeBgr(ReadOnlySpan<byte> input, ReadOnlySpan<byte> frame, ReadOnlySpan<byte> foreground, Span<byte> output, byte[] rowBuffer)
    {
        int inStride = _width * 3, outStride = _outputWidth * 3;
        int upperRow = -1, lowerRow = -1;
        ref byte frameBase = ref MemoryMarshal.GetReference(frame);
        ref byte maskBase = ref MemoryMarshal.GetReference(foreground);
        ref byte outBase = ref MemoryMarshal.GetReference(output);
        ref byte rowBase = ref MemoryMarshal.GetArrayDataReference(rowBuffer);

        for (int y = 0; y < _ys.Length; y++)
        {
            var row = _ys[y];
            EnsureRows(input, row.First, row.Second, 3, inStride, ref upperRow, ref lowerRow);
            Vertical(ref rowBase, outStride, row.Fraction);
            BlurCompositor.CompositeRow(
                ref Unsafe.Add(ref frameBase, y * outStride),
                ref rowBase,
                ref Unsafe.Add(ref maskBase, y * _outputWidth),
                ref Unsafe.Add(ref outBase, y * outStride),
                _outputWidth);
        }
    }

    private void EnsureRows(ReadOnlySpan<byte> input, int first, int second, int channels, int inStride, ref int upperRow, ref int lowerRow)
    {
        if (first != upperRow)
        {
            if (first == lowerRow)
            {
                (_top, _bottom) = (_bottom, _top);
                lowerRow = -1;
            }
            else
            {
                Expand(input.Slice(first * inStride, inStride), _top, channels);
            }
            upperRow = first;
        }
        if (second != lowerRow)
        {
            if (second == upperRow)
                _top.AsSpan(0, _outputWidth * channels).CopyTo(_bottom);
            else
                Expand(input.Slice(second * inStride, inStride), _bottom, channels);
            lowerRow = second;
        }
    }

    private void Expand(ReadOnlySpan<byte> source, int[] dest, int channels)
    {
        ref byte src = ref MemoryMarshal.GetReference(source);
        ref int dst = ref MemoryMarshal.GetArrayDataReference(dest);
        ref Sample xs = ref MemoryMarshal.GetArrayDataReference(_xs);
        int count = _xs.Length;
        if (channels == 3)
        {
            for (int x = 0, d = 0; x < count; x++, d += 3)
            {
                var s = Unsafe.Add(ref xs, x);
                int a = s.First * 3, b = s.Second * 3, f = s.Fraction, g = 256 - f;
                Unsafe.Add(ref dst, d) = Unsafe.Add(ref src, a) * g + Unsafe.Add(ref src, b) * f;
                Unsafe.Add(ref dst, d + 1) = Unsafe.Add(ref src, a + 1) * g + Unsafe.Add(ref src, b + 1) * f;
                Unsafe.Add(ref dst, d + 2) = Unsafe.Add(ref src, a + 2) * g + Unsafe.Add(ref src, b + 2) * f;
            }
            return;
        }
        if (channels == 1)
        {
            for (int x = 0; x < count; x++)
            {
                var s = Unsafe.Add(ref xs, x);
                int f = s.Fraction;
                Unsafe.Add(ref dst, x) = Unsafe.Add(ref src, s.First) * (256 - f) + Unsafe.Add(ref src, s.Second) * f;
            }
            return;
        }
        for (int x = 0; x < count; x++)
        {
            var s = Unsafe.Add(ref xs, x);
            int f = s.Fraction, g = 256 - f;
            for (int c = 0; c < channels; c++)
                Unsafe.Add(ref dst, x * channels + c) = Unsafe.Add(ref src, s.First * channels + c) * g + Unsafe.Add(ref src, s.Second * channels + c) * f;
        }
    }

    private void Vertical(ref byte dest, int count, int fraction)
    {
        ref int upper = ref MemoryMarshal.GetArrayDataReference(_top);
        if (fraction == 0)
        {
            int i = 0;
            if (Vector.IsHardwareAccelerated)
            {
                int lanes = Vector<int>.Count, block = 4 * lanes;
                var half8 = new Vector<int>(128);
                for (; i + block <= count; i += block)
                {
                    var a = Shift8(ref Unsafe.Add(ref upper, i), half8);
                    var b = Shift8(ref Unsafe.Add(ref upper, i + lanes), half8);
                    var c = Shift8(ref Unsafe.Add(ref upper, i + 2 * lanes), half8);
                    var d = Shift8(ref Unsafe.Add(ref upper, i + 3 * lanes), half8);
                    var bytes = Vector.Narrow(
                        Vector.Narrow(Vector.AsVectorUInt32(a), Vector.AsVectorUInt32(b)),
                        Vector.Narrow(Vector.AsVectorUInt32(c), Vector.AsVectorUInt32(d)));
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dest, i), bytes);
                }
            }
            for (; i < count; i++)
                Unsafe.Add(ref dest, i) = (byte)((Unsafe.Add(ref upper, i) + 128) >> 8);
            return;
        }
        ref int lower = ref MemoryMarshal.GetArrayDataReference(_bottom);
        int g = 256 - fraction;
        int start = 0;
        if (Vector.IsHardwareAccelerated)
        {
            int lanes = Vector<int>.Count, block = 4 * lanes;
            var upperWeight = new Vector<int>(g);
            var lowerWeight = new Vector<int>(fraction);
            var half = new Vector<int>(32768);
            for (; start + block <= count; start += block)
            {
                var a = Blend(ref Unsafe.Add(ref upper, start), ref Unsafe.Add(ref lower, start), upperWeight, lowerWeight, half);
                var b = Blend(ref Unsafe.Add(ref upper, start + lanes), ref Unsafe.Add(ref lower, start + lanes), upperWeight, lowerWeight, half);
                var c = Blend(ref Unsafe.Add(ref upper, start + 2 * lanes), ref Unsafe.Add(ref lower, start + 2 * lanes), upperWeight, lowerWeight, half);
                var d = Blend(ref Unsafe.Add(ref upper, start + 3 * lanes), ref Unsafe.Add(ref lower, start + 3 * lanes), upperWeight, lowerWeight, half);
                var bytes = Vector.Narrow(
                    Vector.Narrow(Vector.AsVectorUInt32(a), Vector.AsVectorUInt32(b)),
                    Vector.Narrow(Vector.AsVectorUInt32(c), Vector.AsVectorUInt32(d)));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dest, start), bytes);
            }
        }
        for (int i = start; i < count; i++)
            Unsafe.Add(ref dest, i) = (byte)((Unsafe.Add(ref upper, i) * g + Unsafe.Add(ref lower, i) * fraction + 32768) >> 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<int> Shift8(ref int upper, Vector<int> half)
    {
        var u = Unsafe.ReadUnaligned<Vector<int>>(ref Unsafe.As<int, byte>(ref upper));
        return Vector.ShiftRightLogical(u + half, 8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<int> Blend(ref int upper, ref int lower, Vector<int> upperWeight, Vector<int> lowerWeight, Vector<int> half)
    {
        var u = Unsafe.ReadUnaligned<Vector<int>>(ref Unsafe.As<int, byte>(ref upper));
        var l = Unsafe.ReadUnaligned<Vector<int>>(ref Unsafe.As<int, byte>(ref lower));
        return Vector.ShiftRightLogical(u * upperWeight + l * lowerWeight + half, 16);
    }
}
