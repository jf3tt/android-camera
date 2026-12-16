namespace AndroidCamera.Core.Video;

/// <summary>Box-average to a small image, then interpolate between block centres for a smooth blur.</summary>
internal sealed class BlurCompositor
{
    private readonly FrameSize _size;
    private readonly byte[] _output;
    private byte[] _small = [];
    private BilinearScale? _scale;
    private int _block;

    public BlurCompositor(FrameSize size)
    {
        if (size.Width <= 0 || size.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(size), "Frame size dimensions must be positive.");
        _size = size;
        _output = new byte[checked(size.Width * size.Height * 3)];
    }

    public byte[] Apply(ReadOnlySpan<byte> frame, ReadOnlySpan<byte> foreground, int strength)
    {
        int expectedPixels = _size.Width * _size.Height;
        if (frame.Length != expectedPixels * 3)
            throw new ArgumentException($"Expected BGR24 frame of {expectedPixels * 3} bytes, got {frame.Length}.", nameof(frame));
        if (foreground.Length != expectedPixels)
            throw new ArgumentException($"Expected mask of {expectedPixels} bytes, got {foreground.Length}.", nameof(foreground));

        int clampedStrength = Math.Clamp(strength, 1, 100);
        int block = Math.Max(4, 4 + (int)((long)clampedStrength * _size.Width / 3200));
        int w = (_size.Width + block - 1) / block, h = (_size.Height + block - 1) / block;
        if (_block != block)
        {
            _small = new byte[w * h * 3];
            _scale = new BilinearScale(w, h, _size.Width, _size.Height);
            _block = block;
        }
        for (int y = 0; y < h; y++)
        {
            int top = (int)((long)y * _size.Height / h), bottom = (int)((long)(y + 1) * _size.Height / h);
            for (int x = 0; x < w; x++)
            {
                int left = (int)((long)x * _size.Width / w), right = (int)((long)(x + 1) * _size.Width / w);
                int b = 0, g = 0, r = 0;
                for (int row = top; row < bottom; row++)
                {
                    var pixels = frame.Slice(3 * (row * _size.Width + left), 3 * (right - left));
                    for (int i = 0; i < pixels.Length; i += 3)
                    {
                        b += pixels[i];
                        g += pixels[i + 1];
                        r += pixels[i + 2];
                    }
                }
                int area = Math.Max(1, (bottom - top) * (right - left));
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
internal sealed class BilinearScale
{
    private readonly int _width, _height, _outputWidth, _outputHeight;
    private readonly Sample[] _xs;
    private readonly Sample[] _ys;
    private byte[] _top, _bottom;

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
        _top = new byte[outputWidth * 3];
        _bottom = new byte[outputWidth * 3];
    }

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
        if (channels is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(channels));
        int expectedIn = _width * _height * channels;
        int expectedOut = _outputWidth * _outputHeight * channels;
        if (input.Length < expectedIn) throw new ArgumentException($"Expected at least {expectedIn} input bytes, got {input.Length}.", nameof(input));
        if (output.Length < expectedOut) throw new ArgumentException($"Expected at least {expectedOut} output bytes, got {output.Length}.", nameof(output));

        int previous = -1, stride = _outputWidth * channels;
        for (int y = 0; y < _ys.Length; y++)
        {
            var row = _ys[y];
            if (row.First != previous)
            {
                if (previous >= 0 && row.First == previous + 1)
                    (_top, _bottom) = (_bottom, _top);
                else
                    Expand(input[(row.First * _width * channels)..], _top, channels);
                Expand(input[(row.Second * _width * channels)..], _bottom, channels);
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
