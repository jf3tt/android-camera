namespace AndroidCamera.Core.Video;

/// <summary>The picture adjustments a decoder applies, as the ffmpeg filter chain does: centred zoom, mirror, brightness, contrast, saturation.</summary>
public readonly record struct PictureSettings(int Zoom, bool Mirror, int Light, int Contrast, int Color)
{
    public static PictureSettings From(Preferences p) => new(p.Zoom, p.Mirror, p.Light, p.Contrast, p.Color);

    public bool HasColorAdjustment => Light != 0 || Contrast != 100 || Color != 100;

    /// <summary>The centred region of a source picture that remains after zoom (even sizes, like ffmpeg's crop).</summary>
    public (int X, int Y, int Width, int Height) CropRect(int sourceWidth, int sourceHeight)
    {
        if (Zoom == 100) return (0, 0, sourceWidth, sourceHeight);
        var w = Math.Max(2, sourceWidth * 100 / Zoom / 2 * 2);
        var h = Math.Max(2, sourceHeight * 100 / Zoom / 2 * 2);
        return ((sourceWidth - w) / 2, (sourceHeight - h) / 2, w, h);
    }

    /// <summary>
    /// Where a picture of the given size lands in the output: scaled to fit and centred, never stretched
    /// (the same letterboxing as the ffmpeg chain, with even sizes).
    /// </summary>
    public static (int X, int Y, int Width, int Height) Letterbox(int pictureWidth, int pictureHeight, int outputWidth, int outputHeight)
    {
        var scale = Math.Min((double)outputWidth / pictureWidth, (double)outputHeight / pictureHeight);
        var w = Math.Clamp((int)(pictureWidth * scale) / 2 * 2, 2, outputWidth);
        var h = Math.Clamp((int)(pictureHeight * scale) / 2 * 2, 2, outputHeight);
        return ((outputWidth - w) / 2, (outputHeight - h) / 2, w, h);
    }
}
