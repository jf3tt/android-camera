using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace AndroidCamera.Core.Video;

/// <summary>The landscape model takes normalized RGB planes and returns foreground probabilities.</summary>
public interface IPersonSegmenter : IDisposable
{
    void Predict(float[] rgb, float[] foreground);
}

/// <summary>Owned by one source run. Only the inference task touches the model and its input tensor.</summary>
internal sealed class BackgroundBlur(FrameSize size, Func<IPersonSegmenter> create, ILogger log) : IAsyncDisposable
{
    public const int MaskWidth = 256, MaskHeight = 144;
    private const int Pixels = MaskWidth * MaskHeight;
    private readonly float[] _rgb = new float[3 * Pixels];
    private readonly float[] _prediction = new float[Pixels];
    private readonly byte[] _lowMask = new byte[Pixels];
    private readonly BilinearScale _scale = new(MaskWidth, MaskHeight, size.Width, size.Height);
    private readonly BlurCompositor _compositor = new(size);
    private byte[] _front = new byte[size.Width * size.Height];
    private byte[] _back = new byte[size.Width * size.Height];
    private IPersonSegmenter? _model;
    private Task<bool>? _pending;
    private long _next;
    private bool _hasMask, _discardPending, _failed;

    public ReadOnlySpan<byte> Process(ReadOnlySpan<byte> frame, Preferences settings)
    {
        if (!settings.BackgroundBlur)
        {
            _hasMask = false;
            _discardPending = _pending != null;
            _failed = false;
            return frame;
        }

        if (_pending is { IsCompleted: true })
        {
            bool success = _pending.GetAwaiter().GetResult();
            if (!_discardPending && success)
            {
                (_front, _back) = (_back, _front);
                _hasMask = true;
            }
            if (!success) _hasMask = false;
            _failed = !success && !_discardPending;
            _discardPending = false;
            _pending = null;
        }

        var now = Stopwatch.GetTimestamp();
        if (_pending == null && !_failed && now >= _next)
        {
            PackRgb(frame, size, _rgb);
            _pending = Task.Run(Infer);
            _next = now + Stopwatch.Frequency / 15;
        }
        return _hasMask ? _compositor.Apply(frame, _front, settings.BlurStrength) : frame;
    }

    private bool Infer()
    {
        try
        {
            _model ??= create();
            _model.Predict(_rgb, _prediction);
            for (int i = 0; i < Pixels; i++)
                _lowMask[i] = (byte)Math.Clamp(_prediction[i] * 255f + 0.5f, 0f, 255f);
            _scale.Resize(_lowMask, _back, 1);
            return true;
        }
        catch (Exception e)
        {
            log.LogError(e, "Background segmentation failed. Toggle blur to retry.");
            _model?.Dispose();
            _model = null;
            return false;
        }
    }

    internal static void PackRgb(ReadOnlySpan<byte> frame, FrameSize size, Span<float> rgb)
    {
        for (int y = 0; y < MaskHeight; y++)
        {
            int row = (2 * y + 1) * size.Height / (2 * MaskHeight) * size.Width;
            for (int x = 0; x < MaskWidth; x++)
            {
                int index = 3 * (row + (2 * x + 1) * size.Width / (2 * MaskWidth));
                int pixel = y * MaskWidth + x;
                rgb[pixel] = frame[index + 2] / 255f;
                rgb[Pixels + pixel] = frame[index + 1] / 255f;
                rgb[2 * Pixels + pixel] = frame[index] / 255f;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_pending != null) await _pending.ConfigureAwait(false);
        _model?.Dispose();
    }
}
