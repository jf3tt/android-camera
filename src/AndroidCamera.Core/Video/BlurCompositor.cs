namespace AndroidCamera.Core.Video;

/// <summary>Box-average to a small image, then interpolate between block centres for a smooth blur.</summary>
internal sealed class BlurCompositor(FrameSize size)
{
    private readonly byte[] _output = new byte[size.FrameBytes];
    private byte[] _small = [];
    private BilinearScale? _scale;
    private int _block;

    public byte[] Apply(ReadOnlySpan<byte> frame, ReadOnlySpan<byte> foreground, int strength)
    {
        int block = 4 + strength * size.Width / 3200;
        int w = (size.Width + block - 1) / block, h = (size.Height + block - 1) / block;
        if (_block != block)
        {
            _small = new byte[w * h * 3];
            _scale = new BilinearScale(w, h, size.Width, size.Height);
            _block = block;
        }
        for (int y = 0; y < h; y++)
        {
            int top = y * size.Height / h, bottom = (y + 1) * size.Height / h;
            for (int x = 0; x < w; x++)
            {
                int left = x * size.Width / w, right = (x + 1) * size.Width / w;
                int b = 0, g = 0, r = 0;
                for (int row = top; row < bottom; row++)
                {
                    var pixels = frame.Slice(3 * (row * size.Width + left), 3 * (right - left));
                    for (int i = 0; i < pixels.Length; i += 3)
                    {
                        b += pixels[i];
                        g += pixels[i + 1];
                        r += pixels[i + 2];
                    }
                }
                int area = (bottom - top) * (right - left);
                int offset = 3 * (y * w + x);
                _small[offset] = (byte)(b / area);
                _small[offset + 1] = (byte)(g / area);
                _small[offset + 2] = (byte)(r / area);
            }
        }
        _scale!.Resize(_small, _output, 3);
        for (int p = 0, i = 0; p < foreground.Length; p++, i += 3)
        {
            int alpha = foreground[p];
            if (alpha == 0) continue;
            for (int c = i; c < i + 3; c++)
                _output[c] = (byte)((frame[c] * alpha + _output[c] * (255 - alpha) + 127) / 255);
        }
        return _output;
    }
}

/// <summary>Pixel-centred, fixed-point interpolation. Cache horizontally expanded rows during upsampling.</summary>
internal sealed class BilinearScale(int width, int height, int outputWidth, int outputHeight)
{
    private readonly Sample[] _xs = Axis(width, outputWidth);
    private readonly Sample[] _ys = Axis(height, outputHeight);
    private byte[] _top = new byte[outputWidth * 3], _bottom = new byte[outputWidth * 3];

    private readonly record struct Sample(int First, int Second, int Fraction);

    private static Sample[] Axis(int input, int output)
    {
        var samples = new Sample[output];
        for (int i = 0; i < output; i++)
        {
            double pos = Math.Clamp((i + 0.5) * input / output - 0.5, 0, input - 1);
            int first = (int)pos;
            samples[i] = new(first, Math.Min(first + 1, input - 1), (int)Math.Round((pos - first) * 256));
        }
        return samples;
    }

    public void Resize(ReadOnlySpan<byte> input, Span<byte> output, int channels)
    {
        int previous = -1, stride = outputWidth * channels;
        for (int y = 0; y < _ys.Length; y++)
        {
            var row = _ys[y];
            if (row.First != previous)
            {
                if (previous >= 0 && row.First == previous + 1)
                    (_top, _bottom) = (_bottom, _top);
                else
                    Expand(input[(row.First * width * channels)..], _top, channels);
                Expand(input[(row.Second * width * channels)..], _bottom, channels);
                previous = row.First;
            }
            var dest = output.Slice(y * stride, stride);
            for (int i = 0; i < dest.Length; i++)
                dest[i] = Mix(_top[i], _bottom[i], row.Fraction);
        }
    }

    private void Expand(ReadOnlySpan<byte> source, Span<byte> dest, int channels)
    {
        for (int x = 0; x < _xs.Length; x++)
        {
            var s = _xs[x];
            for (int c = 0; c < channels; c++)
                dest[x * channels + c] = Mix(source[s.First * channels + c], source[s.Second * channels + c], s.Fraction);
        }
    }

    private static byte Mix(int a, int b, int fraction) => (byte)(a + (((b - a) * fraction + 128) >> 8));
}
