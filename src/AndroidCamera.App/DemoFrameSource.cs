using System.Runtime.InteropServices.WindowsRuntime;
using AndroidCamera.Core;
using AndroidCamera.Core.Abstractions;
using AndroidCamera.Core.Video;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace AndroidCamera.App;

/// <summary>
/// Streams a still image instead of a phone, for screenshots and demos. Used only when
/// <see cref="Variable"/> names an image file; a normal start never creates it.
/// The picture goes through the same <see cref="FrameOutput"/> as a phone's, so the preview, the statistics and
/// the virtual camera behave as usual. Zoom, mirror, brightness, contrast and saturation apply live.
/// </summary>
internal sealed class DemoFrameSource(string imagePath) : IFrameSource
{
    public const string Variable = "ANDROIDCAMERA_DEMO_IMAGE";

    public async Task RunAsync(Preferences preferences, FrameOutput output, CancellationToken cancellationToken)
    {
        var file = await StorageFile.GetFileFromPathAsync(imagePath).AsTask(cancellationToken);
        output.LivePicture = true;
        var fps = int.TryParse(preferences.FPS, out var f) ? Math.Clamp(f, 1, 60) : 30;
        var frame = new byte[output.Size.Width * output.Size.Height * 3];
        PictureSettings? rendered = null;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1.0 / fps));
        do
        {
            var picture = output.Picture;
            if (rendered != picture)
            {
                await RenderAsync(file, picture, output.Size, frame, cancellationToken);
                rendered = picture;
            }
            output.Deliver(frame);
        }
        while (await timer.WaitForNextTickAsync(cancellationToken));
    }

    /// <summary>Draws the image into a BGR24 frame: centred zoom, letterboxed like the decoders, mirrored and colour-adjusted.</summary>
    private static async Task RenderAsync(StorageFile file, PictureSettings picture, FrameSize size, byte[] frame, CancellationToken ct)
    {
        using var stream = await file.OpenReadAsync().AsTask(ct);
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(ct);
        int srcW = (int)decoder.OrientedPixelWidth, srcH = (int)decoder.OrientedPixelHeight;
        var (cx, cy, cw, ch) = picture.CropRect(srcW, srcH);
        var (lx, ly, lw, lh) = PictureSettings.Letterbox(cw, ch, size.Width, size.Height);
        var scale = (double)lw / cw;
        uint scaledW = (uint)Math.Max(1, Math.Round(srcW * scale)), scaledH = (uint)Math.Max(1, Math.Round(srcH * scale));
        uint x = Math.Min((uint)(cx * scale), scaledW - 1), y = Math.Min((uint)(cy * scale), scaledH - 1);
        uint w = Math.Min((uint)lw, scaledW - x), h = Math.Min((uint)lh, scaledH - y);
        var transform = new BitmapTransform
        {
            ScaledWidth = scaledW,
            ScaledHeight = scaledH,
            Bounds = new BitmapBounds { X = x, Y = y, Width = w, Height = h },
            Flip = picture.Mirror ? BitmapFlip.Horizontal : BitmapFlip.None,
            InterpolationMode = BitmapInterpolationMode.Fant,
        };
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(ct);
        var bgra = data.DetachPixelData();

        Array.Clear(frame);
        double contrast = picture.Contrast / 100.0, saturation = picture.Color / 100.0, light = picture.Light * 2.55;
        for (var row = 0; row < h; row++)
        {
            var src = row * (int)w * 4;
            var dst = ((ly + row) * size.Width + lx) * 3;
            for (var col = 0; col < w; col++, src += 4, dst += 3)
            {
                double b = bgra[src], g = bgra[src + 1], r = bgra[src + 2];
                if (picture.HasColorAdjustment)
                {
                    var gray = 0.114 * b + 0.587 * g + 0.299 * r;
                    b = (gray + (b - gray) * saturation - 128) * contrast + 128 + light;
                    g = (gray + (g - gray) * saturation - 128) * contrast + 128 + light;
                    r = (gray + (r - gray) * saturation - 128) * contrast + 128 + light;
                }
                frame[dst] = (byte)Math.Clamp(b, 0, 255);
                frame[dst + 1] = (byte)Math.Clamp(g, 0, 255);
                frame[dst + 2] = (byte)Math.Clamp(r, 0, 255);
            }
        }
    }
}
