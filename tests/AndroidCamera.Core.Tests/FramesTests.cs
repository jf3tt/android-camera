using AndroidCamera.Core;

namespace AndroidCamera.Core.Tests;

public class FramesTests
{
    [Fact]
    public void ThumbnailHalvesA720pFrameAndKeepsColour()
    {
        const int w = 1280, h = 720;
        var frame = new byte[w * h * 3];
        for (var i = 0; i < frame.Length; i += 3) (frame[i], frame[i + 1], frame[i + 2]) = (10, 20, 250); // BGR: red
        var th = Thumbnail.Create(frame, w, h);
        Assert.Equal((640, 360, 640 * 360 * 3), (th.Width, th.Height, th.Pixels.Length));
        var bgra = new byte[th.Width * th.Height * 4];
        th.CopyToBgra(bgra);
        var o = 4 * (100 * th.Width + 100);
        Assert.Equal((10, 20, 250, 255), (bgra[o], bgra[o + 1], bgra[o + 2], bgra[o + 3]));
    }

    [Fact]
    public void ThumbnailAveragesNoise()
    {
        // A 1080p checkerboard of black and white pixels must become even gray,
        // not keep one of the two colours as nearest-neighbour sampling would.
        const int w = 1920, h = 1080;
        var frame = new byte[w * h * 3];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                if ((x + y) % 2 == 0)
                {
                    var i = 3 * (y * w + x);
                    frame[i] = frame[i + 1] = frame[i + 2] = 255;
                }
        var th = Thumbnail.Create(frame, w, h);
        Assert.Equal((960, 540), (th.Width, th.Height));
        Assert.All(th.Pixels, v => Assert.InRange(v, 120, 135));
    }

    [Fact]
    public void HalveMatchesBlockAverage()
    {
        // The fast 2×2 path must match the generic block average (up to rounding).
        const int w = 1280, h = 720;
        var frame = new byte[w * h * 3];
        for (var i = 0; i < frame.Length; i++) frame[i] = unchecked((byte)(i * 31 + i / 7));
        var got = Thumbnail.Create(frame, w, h);
        for (var y = 0; y < got.Height; y++)
            for (var x = 0; x < got.Width; x++)
                for (var ch = 0; ch < 3; ch++)
                {
                    var sum = 0;
                    for (var dy = 0; dy < 2; dy++)
                        for (var dx = 0; dx < 2; dx++)
                            sum += frame[3 * ((2 * y + dy) * w + 2 * x + dx) + ch];
                    var d = got.Pixels[3 * (y * got.Width + x) + ch] - sum / 4;
                    Assert.InRange(d, 0, 1);
                }
    }

    [Fact]
    public void ThumbnailReducesLargeFramesByIntegerFactor()
    {
        Assert.Equal(1, Thumbnail.Scale(640));
        Assert.Equal(1, Thumbnail.Scale(960));
        Assert.Equal(2, Thumbnail.Scale(1280));
        Assert.Equal(3, Thumbnail.Scale(2561));
        var th = Thumbnail.Create(new byte[2880 * 1620 * 3], 2880, 1620); // generic path, f = 3
        Assert.Equal((960, 540), (th.Width, th.Height));
    }

    [Fact]
    public void TailKeepsTheLastCharacters()
    {
        // Only the last 10 bytes survive: "0123456789" is exactly the limit.
        var t = new TailBuffer(10);
        t.Append("dropped line\n");
        t.Append("0123456789");
        Assert.Equal("0123456789", t.LastLine());
        t.Append("ab");
        Assert.Equal("23456789ab", t.LastLine());
        t = new TailBuffer(100);
        t.Append(new string('x', 10) + "\nlast\r\n");
        Assert.Equal("last", t.LastLine());
        Assert.Equal("", new TailBuffer(10).LastLine());
    }

    [Fact]
    public async Task CountingStreamCountsBytesRead()
    {
        long n = 0;
        await using var s = new CountingStream(new MemoryStream(new byte[100]), k => n += k);
        var buf = new byte[30];
        while (await s.ReadAsync(buf) > 0) { }
        Assert.Equal(100, n);
    }
}
