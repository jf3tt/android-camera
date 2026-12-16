namespace AndroidCamera.Core.Video;

/// <summary>A region of the frame, in pixels; fractional so the crop can move smoothly.</summary>
public readonly record struct CropRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public double CenterX => X + Width / 2;
    public double CenterY => Y + Height / 2;

    public static CropRect Full(FrameSize size) => new(0, 0, size.Width, size.Height);

    public static CropRect FromCenter(double centerX, double centerY, double width, double height) =>
        new(centerX - width / 2, centerY - height / 2, width, height);

    /// <summary>How much this crop magnifies a frame of the given height.</summary>
    public double ZoomOf(FrameSize size) => size.Height / Height;

    /// <summary>Within half a pixel of the whole frame: nothing to crop.</summary>
    public bool IsFull(FrameSize size) =>
        Math.Abs(X) < 0.5 && Math.Abs(Y) < 0.5 && Math.Abs(Width - size.Width) < 0.5 && Math.Abs(Height - size.Height) < 0.5;
}

/// <summary>How auto framing frames people (from the settings, as fractions).</summary>
/// <param name="Tightness">0 frames loosely (more room around the person), 1 as close as the minimum margin allows.</param>
/// <param name="MaxZoom">The largest magnification auto framing may add, at least 1.</param>
public readonly record struct FramingOptions(double Tightness, double MaxZoom)
{
    public static FramingOptions From(Preferences p) =>
        new(Math.Clamp(p.FramingTightness, 0, 100) / 100.0, Math.Max(1.0, p.FramingMaxZoom / 100.0));
}

/// <summary>
/// Where the crop should be for the faces found in a frame. Pure and deterministic, so it is unit tested.
/// The crop always has the frame's aspect ratio (the output keeps its resolution and shape) and never leaves the frame,
/// so it can never show anything that is not in the picture.
/// </summary>
public static class FramingGeometry
{
    /// <summary>Faces smaller than this fraction of the largest face's height are people further back; they are not framed.</summary>
    public const double CompanionFaceRatio = 0.6;

    // The head and shoulders around a face box: detector boxes run from the forehead to the chin.
    private const double HeadroomAbove = 0.3, ShouldersBelow = 1.0, ShoulderWidth = 1.0;

    /// <summary>The margin on each side of the head and shoulders, as a fraction of their height, from loose to tight.</summary>
    public const double LooseMargin = 0.35, MinimumMargin = 0.05;

    /// <summary>
    /// Picks the people to frame: the largest face and everyone about as close to the camera (a face at least
    /// <see cref="CompanionFaceRatio"/> of its height), so two people side by side are both kept in view.
    /// </summary>
    public static List<FaceBox> SelectSubjects(IReadOnlyList<FaceBox> faces)
    {
        if (faces.Count == 0) return [];
        double largest = faces.Max(f => f.Height);
        return faces.Where(f => f.Height >= largest * CompanionFaceRatio).ToList();
    }

    /// <summary>The head and shoulders of everyone selected, as one box (it may extend past the frame).</summary>
    public static CropRect SubjectBox(IReadOnlyList<FaceBox> subjects)
    {
        double left = double.MaxValue, top = double.MaxValue, right = double.MinValue, bottom = double.MinValue;
        foreach (var f in subjects)
        {
            left = Math.Min(left, f.X - ShoulderWidth * f.Width);
            right = Math.Max(right, f.Right + ShoulderWidth * f.Width);
            top = Math.Min(top, f.Y - HeadroomAbove * f.Height);
            bottom = Math.Max(bottom, f.Bottom + ShouldersBelow * f.Height);
        }
        return new CropRect(left, top, right - left, bottom - top);
    }

    /// <summary>
    /// The crop that frames the faces: the head and shoulders plus a margin set by the tightness, magnified at most
    /// <see cref="FramingOptions.MaxZoom"/>, kept inside <paramref name="content"/> (the picture without letterbox bars)
    /// when it fits there and always inside the frame. No faces: the whole frame.
    /// </summary>
    public static CropRect Target(IReadOnlyList<FaceBox> faces, FrameSize frame, CropRect content, FramingOptions options)
    {
        var full = CropRect.Full(frame);
        var subjects = SelectSubjects(faces);
        if (subjects.Count == 0) return full;
        var subject = SubjectBox(subjects);
        double aspect = (double)frame.Width / frame.Height;
        double margin = LooseMargin + (MinimumMargin - LooseMargin) * Math.Clamp(options.Tightness, 0, 1);
        double height = Math.Max(subject.Height * (1 + 2 * margin), subject.Width * (1 + 2 * margin) / aspect);

        double minHeight = frame.Height / Math.Max(1, options.MaxZoom);
        double fitsContent = Math.Min(content.Height, content.Width / aspect);
        // Stay inside the picture (no letterbox bars) when the zoom limit allows it; otherwise the whole frame is the limit.
        double maxHeight = fitsContent >= minHeight ? fitsContent : frame.Height;
        height = Math.Clamp(height, minHeight, Math.Max(minHeight, maxHeight));
        height = Math.Min(height, frame.Height);
        double width = height * aspect;

        double cx = Place(subject.CenterX, width, content.X, content.Right, frame.Width);
        double cy = Place(subject.CenterY, height, content.Y, content.Bottom, frame.Height);
        return CropRect.FromCenter(cx, cy, width, height);
    }

    /// <summary>
    /// Moves a crop the least distance needed to bring it inside <paramref name="content"/> when it fits there, and
    /// inside the frame in any case. Also shrinks a crop larger than the frame, keeping its aspect ratio.
    /// </summary>
    public static CropRect Constrain(CropRect crop, FrameSize frame, CropRect content)
    {
        double aspect = (double)frame.Width / frame.Height;
        double height = Math.Clamp(crop.Height, 1, frame.Height);
        double width = Math.Min(height * aspect, frame.Width);
        double cx = Place(crop.CenterX, width, content.X, content.Right, frame.Width);
        double cy = Place(crop.CenterY, height, content.Y, content.Bottom, frame.Height);
        return CropRect.FromCenter(cx, cy, width, height);
    }

    private static double Place(double center, double size, double lo, double hi, double frame)
    {
        if (size <= hi - lo) return Math.Clamp(center, lo + size / 2, hi - size / 2);
        // Larger than the picture: centre it on the picture, inside the frame.
        return Math.Clamp((lo + hi) / 2, size / 2, frame - size / 2);
    }

    /// <summary>
    /// Finds letterbox or pillarbox bars: equal runs of black rows (or columns) at opposite edges, as the decoders pad a
    /// picture whose shape differs from the output. Bars on one side only are a dark scene, not padding. A sparse
    /// sample per line keeps this cheap. Returns the whole frame when there are none.
    /// </summary>
    public static CropRect FindContent(ReadOnlySpan<byte> frame, FrameSize size)
    {
        int top = 0, bottom = 0, left = 0, right = 0;
        int maxRows = size.Height / 2 - 1, maxColumns = size.Width / 2 - 1;
        while (top < maxRows && RowIsBlack(frame, size, top)) top++;
        if (top > 0) while (bottom < maxRows && RowIsBlack(frame, size, size.Height - 1 - bottom)) bottom++;
        while (left < maxColumns && ColumnIsBlack(frame, size, left)) left++;
        if (left > 0) while (right < maxColumns && ColumnIsBlack(frame, size, size.Width - 1 - right)) right++;
        if (!Symmetric(top, bottom)) top = bottom = 0;
        if (!Symmetric(left, right)) left = right = 0;
        var content = new CropRect(left, top, size.Width - left - right, size.Height - top - bottom);
        // A (nearly) black frame, such as a covered lens, is not a picture with bars.
        return content.Width * content.Height < 0.2 * size.Width * size.Height ? CropRect.Full(size) : content;
    }

    private const int BlackLevel = 8, LineSamples = 64;

    /// <summary>Bars at both edges of about the same size (padding to even sizes can make them differ by a line or two).</summary>
    private static bool Symmetric(int a, int b) => a > 0 && b > 0 && Math.Abs(a - b) <= 2 + Math.Max(a, b) / 10;

    private static bool RowIsBlack(ReadOnlySpan<byte> frame, FrameSize size, int y)
    {
        int samples = Math.Min(LineSamples, size.Width);
        for (int s = 0; s < samples; s++)
        {
            int i = 3 * (y * size.Width + (2 * s + 1) * size.Width / (2 * samples));
            if (frame[i] > BlackLevel || frame[i + 1] > BlackLevel || frame[i + 2] > BlackLevel) return false;
        }
        return true;
    }

    private static bool ColumnIsBlack(ReadOnlySpan<byte> frame, FrameSize size, int x)
    {
        int samples = Math.Min(LineSamples, size.Height);
        for (int s = 0; s < samples; s++)
        {
            int i = 3 * ((2 * s + 1) * size.Height / (2 * samples) * size.Width + x);
            if (frame[i] > BlackLevel || frame[i + 1] > BlackLevel || frame[i + 2] > BlackLevel) return false;
        }
        return true;
    }
}
