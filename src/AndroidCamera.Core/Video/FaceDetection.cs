namespace AndroidCamera.Core.Video;

/// <summary>
/// A face detector with the input and output layout of the Ultra-Light-Fast-Generic-Face-Detector RFB-320 model:
/// a 320x240 RGB picture as three planes normalized to (v - 127) / 128, and for each of its 4420 anchors a
/// (background, face) score pair and a corner box (x1, y1, x2, y2) relative to the picture.
/// </summary>
public interface IFaceDetector : IDisposable
{
    void Detect(float[] input, float[] scores, float[] boxes);
}

/// <summary>A detected face, in pixels of the frame it was found in.</summary>
public readonly record struct FaceBox(double X, double Y, double Width, double Height, float Score)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public double Area => Width * Height;
}

/// <summary>Prepares the detector input from a BGR24 frame and turns its raw output into faces.</summary>
public static class FaceDetection
{
    public const int InputWidth = 320, InputHeight = 240, Anchors = 4420;
    public const int InputPixels = InputWidth * InputHeight;
    public const float MinScore = 0.7f, OverlapLimit = 0.3f;

    /// <summary>
    /// Samples the frame down to the detector input (BGR24, InputWidth x InputHeight). Each sample is the average of the
    /// 2x2 pixels at the centre of its cell, which avoids most aliasing at a fraction of the cost of a full box filter.
    /// The picture is stretched rather than letterboxed: the model was trained on stretched crops and keeps more detail.
    /// </summary>
    internal static void Sample(ReadOnlySpan<byte> frame, FrameSize size, Span<byte> bgr)
    {
        int w = size.Width, h = size.Height;
        Span<int> columns = stackalloc int[InputWidth];
        for (int x = 0; x < InputWidth; x++)
            columns[x] = Math.Clamp((2 * x + 1) * w / (2 * InputWidth), 0, w - 2) * 3;
        for (int y = 0; y < InputHeight; y++)
        {
            int row = Math.Clamp((2 * y + 1) * h / (2 * InputHeight), 0, h - 2);
            var top = frame.Slice(row * w * 3, 2 * w * 3);
            int stride = w * 3;
            var dest = bgr.Slice(y * InputWidth * 3, InputWidth * 3);
            for (int x = 0; x < InputWidth; x++)
            {
                int i = columns[x];
                for (int c = 0; c < 3; c++)
                    dest[3 * x + c] = (byte)((top[i + c] + top[i + 3 + c] + top[stride + i + c] + top[stride + i + 3 + c] + 2) >> 2);
            }
        }
    }

    /// <summary>Converts sampled BGR24 to the model's normalized RGB planes.</summary>
    internal static void Normalize(ReadOnlySpan<byte> bgr, Span<float> input)
    {
        for (int p = 0, i = 0; p < InputPixels; p++, i += 3)
        {
            input[p] = (bgr[i + 2] - 127f) / 128f;
            input[InputPixels + p] = (bgr[i + 1] - 127f) / 128f;
            input[2 * InputPixels + p] = (bgr[i] - 127f) / 128f;
        }
    }

    /// <summary>
    /// Keeps the anchors whose face score reaches <paramref name="minScore"/>, removes overlapping duplicates (greedy
    /// non-maximum suppression, best score first), and scales the boxes to a frame of the given size.
    /// </summary>
    internal static List<FaceBox> Decode(ReadOnlySpan<float> scores, ReadOnlySpan<float> boxes, FrameSize frame,
        float minScore = MinScore, float overlapLimit = OverlapLimit)
    {
        int count = Math.Min(scores.Length / 2, boxes.Length / 4);
        var candidates = new List<FaceBox>();
        for (int i = 0; i < count; i++)
        {
            float score = scores[2 * i + 1];
            if (!(score >= minScore)) continue; // also skips NaN
            double x1 = Math.Clamp(boxes[4 * i], 0f, 1f) * frame.Width, y1 = Math.Clamp(boxes[4 * i + 1], 0f, 1f) * frame.Height;
            double x2 = Math.Clamp(boxes[4 * i + 2], 0f, 1f) * frame.Width, y2 = Math.Clamp(boxes[4 * i + 3], 0f, 1f) * frame.Height;
            if (x2 - x1 < 1 || y2 - y1 < 1) continue;
            candidates.Add(new FaceBox(x1, y1, x2 - x1, y2 - y1, score));
        }
        candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
        var kept = new List<FaceBox>();
        foreach (var c in candidates)
        {
            bool duplicate = false;
            foreach (var k in kept)
            {
                if (Overlap(c, k) > overlapLimit) { duplicate = true; break; }
            }
            if (!duplicate) kept.Add(c);
        }
        return kept;
    }

    /// <summary>Intersection over union.</summary>
    internal static double Overlap(FaceBox a, FaceBox b)
    {
        double w = Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X);
        double h = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y);
        if (w <= 0 || h <= 0) return 0;
        double inter = w * h;
        return inter / (a.Area + b.Area - inter);
    }
}
