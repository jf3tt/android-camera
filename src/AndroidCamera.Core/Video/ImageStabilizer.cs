using System.Diagnostics;
using System.Drawing;

namespace AndroidCamera.Core.Video;

/// <summary>Tracks decoded image motion and reserves 7% of the visible picture for correction.</summary>
internal sealed class ImageStabilizer(FrameSize size)
{
    internal const double Margin = 0.035; // per edge
    private readonly StabilizationFilter _filter = new();
    private byte[] _previous = new byte[GlobalMotion.Width * GlobalMotion.Height];
    private byte[] _current = new byte[GlobalMotion.Width * GlobalMotion.Height];
    private long _lastFrame;
    private CropRect _content;
    private PictureSettings _picture;

    public (CropRect Source, Rectangle Destination) Crop(ReadOnlySpan<byte> frame, PictureSettings picture, CropRect framing)
    {
        if (frame.Length < size.FrameBytes) throw new ArgumentException("The frame is smaller than the output size.", nameof(frame));
        var content = FramingGeometry.FindContent(frame, size);
        Sample(frame, content);
        long now = Stopwatch.GetTimestamp();
        double elapsed = (now - _lastFrame) / (double)Stopwatch.Frequency;
        if (_lastFrame == 0 || elapsed > 0.25 || content != _content || picture != _picture)
            _filter.Reset();
        else
            _filter.Step(GlobalMotion.Estimate(_previous, _current), elapsed);

        (_previous, _current) = (_current, _previous);
        _lastFrame = now;
        _content = content;
        _picture = picture;
        return Compose(size, framing, content, _filter.Offset);
    }

    internal static (CropRect Source, Rectangle Destination) Compose(FrameSize size, CropRect framing, CropRect content, FrameShift offset)
    {
        // Work inside the part of the framing crop that contains picture. Its output viewport stays fixed, so
        // existing letterbox/pillarbox bars stay in place rather than being pulled into the moving crop.
        double left = Math.Max(framing.X, content.X), top = Math.Max(framing.Y, content.Y);
        double right = Math.Min(framing.Right, content.Right), bottom = Math.Min(framing.Bottom, content.Bottom);
        int x = (int)Math.Round((left - framing.X) * size.Width / framing.Width);
        int y = (int)Math.Round((top - framing.Y) * size.Height / framing.Height);
        int endX = (int)Math.Round((right - framing.X) * size.Width / framing.Width);
        int endY = (int)Math.Round((bottom - framing.Y) * size.Height / framing.Height);
        var destination = Rectangle.FromLTRB(x, y, endX, endY);
        if (destination.Width <= 0 || destination.Height <= 0)
            return (framing, new Rectangle(0, 0, size.Width, size.Height));

        double marginX = (right - left) * Margin;
        double marginY = (bottom - top) * Margin;
        // Leave half a source pixel between the limiting crop and the bars for bilinear sampling.
        double limitX = Math.Max(0, marginX - 0.5), limitY = Math.Max(0, marginY - 0.5);
        double dx = Math.Clamp(offset.X * content.Width / GlobalMotion.Width, -limitX, limitX);
        double dy = Math.Clamp(offset.Y * content.Height / GlobalMotion.Height, -limitY, limitY);
        return (new CropRect(left + marginX + dx, top + marginY + dy,
            right - left - 2 * marginX, bottom - top - 2 * marginY), destination);
    }

    private void Sample(ReadOnlySpan<byte> frame, CropRect content)
    {
        // Average four samples per cell to reduce aliasing as edges cross the analysis grid.
        int left = (int)content.X, top = (int)content.Y, width = (int)content.Width, height = (int)content.Height;
        for (int y = 0; y < GlobalMotion.Height; y++)
        {
            int row1 = (top + (4 * y + 1) * height / (4 * GlobalMotion.Height)) * size.Width;
            int row2 = (top + (4 * y + 3) * height / (4 * GlobalMotion.Height)) * size.Width;
            for (int x = 0; x < GlobalMotion.Width; x++)
            {
                int col1 = left + (4 * x + 1) * width / (4 * GlobalMotion.Width);
                int col2 = left + (4 * x + 3) * width / (4 * GlobalMotion.Width);
                _current[y * GlobalMotion.Width + x] = (byte)((Luma(frame, row1 + col1) + Luma(frame, row1 + col2)
                    + Luma(frame, row2 + col1) + Luma(frame, row2 + col2) + 8) >> 4);
            }
        }
    }

    private static int Luma(ReadOnlySpan<byte> bgr, int pixel)
    {
        int i = 3 * pixel;
        return bgr[i] + 2 * bgr[i + 1] + bgr[i + 2];
    }
}

/// <summary>A leaky integral of the measured displacement, in motion sample pixels.</summary>
internal sealed class StabilizationFilter
{
    private const double RecenterSeconds = 0.55, DeadZone = 0.15;

    public FrameShift Offset { get; private set; }

    public void Reset() => Offset = default;

    public void Step(FrameShift shift, double seconds)
    {
        double retain = Math.Exp(-seconds / RecenterSeconds);
        if (shift.X * shift.X + shift.Y * shift.Y < DeadZone * DeadZone) shift = default;
        Offset = new FrameShift(
            Math.Clamp(Offset.X * retain + shift.X, -ImageStabilizer.Margin * GlobalMotion.Width, ImageStabilizer.Margin * GlobalMotion.Width),
            Math.Clamp(Offset.Y * retain + shift.Y, -ImageStabilizer.Margin * GlobalMotion.Height, ImageStabilizer.Margin * GlobalMotion.Height));
    }
}
