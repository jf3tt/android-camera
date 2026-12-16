using System.Drawing;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AndroidCamera.Core.Video;

/// <summary>
/// Scales a fractional region of a BGR24 frame up to the whole frame with bilinear interpolation (8-bit fixed-point
/// weights, pixel-centred sampling). Each source row is interpolated horizontally once and reused for the output rows
/// that need it, which is most of them when zooming in. Owned by the frame thread.
/// </summary>
internal sealed class CropScaler(FrameSize size)
{
    private readonly byte[] _output = new byte[size.FrameBytes];
    private readonly int[] _xOffset = new int[size.Width];
    private readonly int[] _xFraction = new int[size.Width];
    private int[] _upper = new int[size.Width * 3], _lower = new int[size.Width * 3];

    public byte[] Apply(ReadOnlySpan<byte> frame, CropRect crop) =>
        Apply(frame, crop, new Rectangle(0, 0, size.Width, size.Height));

    public byte[] Apply(ReadOnlySpan<byte> frame, CropRect crop, Rectangle destination)
    {
        int width = size.Width, height = size.Height;
        if (frame.Length < size.FrameBytes) throw new ArgumentException("The frame is smaller than the output size.", nameof(frame));
        if (destination.Width <= 0 || destination.Height <= 0 || destination.Left < 0 || destination.Top < 0 ||
            destination.Right > width || destination.Bottom > height)
            throw new ArgumentOutOfRangeException(nameof(destination));
        if (destination.Width != width || destination.Height != height) Array.Clear(_output);
        for (int x = 0; x < destination.Width; x++)
        {
            (int first, int fraction) = Sample(crop.X + (x + 0.5) * crop.Width / destination.Width - 0.5, width);
            _xOffset[x] = first * 3;
            _xFraction[x] = fraction;
        }
        int upperRow = -1, lowerRow = -1;
        ref byte output = ref MemoryMarshal.GetArrayDataReference(_output);
        for (int y = 0; y < destination.Height; y++)
        {
            (int first, int fraction) = Sample(crop.Y + (y + 0.5) * crop.Height / destination.Height - 0.5, height);
            int second = Math.Min(first + 1, height - 1);
            if (first != upperRow)
            {
                if (first == lowerRow)
                {
                    (_upper, _lower) = (_lower, _upper);
                    lowerRow = -1;
                }
                else
                {
                    Horizontal(frame.Slice(first * width * 3, width * 3), _upper, destination.Width);
                }
                upperRow = first;
            }
            if (second != lowerRow)
            {
                Horizontal(frame.Slice(second * width * 3, width * 3), _lower, destination.Width);
                lowerRow = second;
            }
            int start = ((y + destination.Top) * width + destination.Left) * 3;
            Vertical(ref Unsafe.Add(ref output, start), destination.Width * 3, fraction);
        }
        return _output;
    }

    private static (int First, int Fraction) Sample(double position, int length)
    {
        position = Math.Clamp(position, 0, length - 1);
        int first = (int)position;
        int fraction = (int)Math.Round((position - first) * 256);
        if (fraction >= 256)
        {
            first = Math.Min(first + 1, length - 1);
            fraction = 0;
        }
        return (first, fraction);
    }

    /// <summary>One source row resampled to the output width, with 8 extra bits of precision.</summary>
    private void Horizontal(ReadOnlySpan<byte> row, int[] dest, int width)
    {
        ref byte source = ref MemoryMarshal.GetReference(row);
        ref int target = ref MemoryMarshal.GetArrayDataReference(dest);
        ref int offsets = ref MemoryMarshal.GetArrayDataReference(_xOffset);
        ref int fractions = ref MemoryMarshal.GetArrayDataReference(_xFraction);
        int last = row.Length - 3;
        for (int x = 0; x < width; x++)
        {
            int a = Unsafe.Add(ref offsets, x);
            int b = Math.Min(a + 3, last);
            int f = Unsafe.Add(ref fractions, x), g = 256 - f;
            ref int t = ref Unsafe.Add(ref target, 3 * x);
            t = Unsafe.Add(ref source, a) * g + Unsafe.Add(ref source, b) * f;
            Unsafe.Add(ref t, 1) = Unsafe.Add(ref source, a + 1) * g + Unsafe.Add(ref source, b + 1) * f;
            Unsafe.Add(ref t, 2) = Unsafe.Add(ref source, a + 2) * g + Unsafe.Add(ref source, b + 2) * f;
        }
    }

    private void Vertical(ref byte dest, int count, int fraction)
    {
        ref int upper = ref MemoryMarshal.GetArrayDataReference(_upper);
        if (fraction == 0)
        {
            for (int i = 0; i < count; i++)
                Unsafe.Add(ref dest, i) = (byte)((Unsafe.Add(ref upper, i) + 128) >> 8);
            return;
        }
        ref int lower = ref MemoryMarshal.GetArrayDataReference(_lower);
        int g = 256 - fraction;
        int start = 0;
        if (Vector.IsHardwareAccelerated)
        {
            // Four int vectors make one byte vector; the values are already 0..255 after the shift.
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
    private static Vector<int> Blend(ref int upper, ref int lower, Vector<int> upperWeight, Vector<int> lowerWeight, Vector<int> half)
    {
        var u = Unsafe.ReadUnaligned<Vector<int>>(ref Unsafe.As<int, byte>(ref upper));
        var l = Unsafe.ReadUnaligned<Vector<int>>(ref Unsafe.As<int, byte>(ref lower));
        return Vector.ShiftRightLogical(u * upperWeight + l * lowerWeight + half, 16);
    }
}
