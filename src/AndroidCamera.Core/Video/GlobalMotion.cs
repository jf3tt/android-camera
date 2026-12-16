using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace AndroidCamera.Core.Video;

internal readonly record struct FrameShift(double X, double Y)
{
    public static FrameShift operator /(FrameShift shift, double divisor) => new(shift.X / divisor, shift.Y / divisor);
}

/// <summary>Estimates the translation of the background in a pair of small luma images.</summary>
internal static class GlobalMotion
{
    public const int Width = 160, Height = 96;
    private const int Radius = 8, SearchWidth = 2 * Radius + 1;
    private const int TileWidth = 16, TileHeight = 12, GridSize = 5;

    public static FrameShift Estimate(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> current)
    {
        if (previous.Length != Width * Height || current.Length != Width * Height)
            throw new ArgumentException("Unexpected motion sample dimensions.");

        Span<FrameShift> matches = stackalloc FrameShift[4 * (GridSize - 1)];
        Span<int> costs = stackalloc int[SearchWidth * SearchWidth];
        int count = 0;
        // Only the outer ring votes. The central tiles often follow the person instead of the room.
        for (int row = 1; row <= GridSize; row++)
        for (int column = 1; column <= GridSize; column++)
        {
            if (row > 1 && row < GridSize && column > 1 && column < GridSize) continue;
            int x = column * Width / (GridSize + 1) - TileWidth / 2;
            int y = row * Height / (GridSize + 1) - TileHeight / 2;
            if (Match(previous, current, y * Width + x, costs) is { } shift) matches[count++] = shift;
        }

        // Find a joint consensus so unrelated horizontal and vertical votes never create a motion vector.
        int bestCount = 0;
        FrameShift bestSum = default;
        for (int i = 0; i < count; i++)
        {
            int inliers = 0;
            double sumX = 0, sumY = 0;
            for (int j = 0; j < count; j++)
            {
                if (Math.Abs(matches[i].X - matches[j].X) > 1 || Math.Abs(matches[i].Y - matches[j].Y) > 1) continue;
                inliers++;
                sumX += matches[j].X;
                sumY += matches[j].Y;
            }
            if (inliers <= bestCount) continue;
            bestCount = inliers;
            bestSum = new FrameShift(sumX, sumY);
        }
        return bestCount >= 4 && bestCount * 5 >= count * 3 ? bestSum / bestCount : default;
    }

    private static FrameShift? Match(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> current, int start, Span<int> costs)
    {
        int bestCost = int.MaxValue, bestX = 0, bestY = 0;
        for (int dy = -Radius; dy <= Radius; dy++)
        for (int dx = -Radius; dx <= Radius; dx++)
        {
            int cost = Difference(previous, current, start, start + dy * Width + dx);
            costs[(dy + Radius) * SearchWidth + dx + Radius] = cost;
            if (cost >= bestCost) continue;
            bestCost = cost;
            bestX = dx;
            bestY = dy;
        }
        if (bestCost > 24 * TileWidth * (TileHeight / 2)) return null;

        // A match must beat other peaks. Flat, repetitive and badly occluded tiles tend to fail this check.
        int second = int.MaxValue;
        for (int dy = -Radius; dy <= Radius; dy++)
        for (int dx = -Radius; dx <= Radius; dx++)
        {
            if (Math.Abs(dx - bestX) <= 1 && Math.Abs(dy - bestY) <= 1) continue;
            second = Math.Min(second, costs[(dy + Radius) * SearchWidth + dx + Radius]);
        }
        if (second - bestCost < Math.Max(TileWidth * (TileHeight / 2), bestCost / 5)) return null;

        int peak = (bestY + Radius) * SearchWidth + bestX + Radius;
        double x = bestX, y = bestY;
        if (Math.Abs(bestX) < Radius) x += Refine(costs[peak - 1], bestCost, costs[peak + 1]);
        if (Math.Abs(bestY) < Radius) y += Refine(costs[peak - SearchWidth], bestCost, costs[peak + SearchWidth]);
        return new FrameShift(x, y);
    }

    private static double Refine(int left, int center, int right)
    {
        int curvature = left + right - 2 * center;
        return curvature > 0 ? (left - right) / (2.0 * curvature) : 0;
    }

    private static int Difference(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> current, int first, int second)
    {
        if (Sse2.IsSupported)
        {
            var sum = Vector128<ushort>.Zero;
            for (int y = 0; y < TileHeight * Width; y += 2 * Width)
            {
                var a = Vector128.LoadUnsafe(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(previous), (nuint)(first + y));
                var b = Vector128.LoadUnsafe(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(current), (nuint)(second + y));
                sum = Sse2.Add(sum, Sse2.SumAbsoluteDifferences(a, b));
            }
            return sum.GetElement(0) + sum.GetElement(4);
        }

        int distance = 0;
        for (int y = 0; y < TileHeight * Width; y += 2 * Width)
        for (int x = 0; x < TileWidth; x++)
            distance += Math.Abs(previous[first + y + x] - current[second + y + x]);
        return distance;
    }
}
