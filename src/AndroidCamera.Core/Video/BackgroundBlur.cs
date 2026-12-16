using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace AndroidCamera.Core.Video;

/// <summary>The landscape model takes normalized RGB planes and returns foreground probabilities.</summary>
public interface IPersonSegmenter : IDisposable
{
    void Predict(float[] rgb, float[] foreground);
}

/// <summary>Owned by one source run. Only the inference task touches the model and its input tensor.</summary>
internal sealed class BackgroundBlur : IAsyncDisposable
{
    public const int MaskWidth = 256, MaskHeight = 144;
    private const int Pixels = MaskWidth * MaskHeight;

    private readonly FrameSize _size;
    private readonly Func<IPersonSegmenter> _create;
    private readonly ILogger _log;
    private readonly Action<string>? _onError;
    private readonly float[] _rgb = new float[3 * Pixels];
    private readonly float[] _prediction = new float[Pixels];
    private readonly byte[] _lowMask = new byte[Pixels];
    private readonly byte[] _smoothMask = new byte[Pixels];
    private readonly BilinearScale _scale;
    private readonly BlurCompositor _compositor;
    private readonly object _lifecycleGate = new();
    private byte[] _front;
    private byte[] _back;
    private IPersonSegmenter? _model;
    private Task<bool>? _pending;
    private long _next;
    private bool _hasMask, _wasEnabled, _failed, _disposed;
    private volatile bool _discardPending;
    private int _errorReported;
    private string? _lastError;

    public BackgroundBlur(FrameSize size, Func<IPersonSegmenter> create, ILogger log, Action<string>? onError = null)
    {
        if (size.Width <= 0 || size.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(size), "Frame size dimensions must be positive.");
        _size = size;
        _create = create;
        _log = log;
        _onError = onError;
        _scale = new BilinearScale(MaskWidth, MaskHeight, size.Width, size.Height);
        _compositor = new BlurCompositor(size);
        _front = new byte[size.Width * size.Height];
        _back = new byte[size.Width * size.Height];
    }

    public ReadOnlySpan<byte> Process(ReadOnlySpan<byte> frame, Preferences settings)
    {
        Task<bool>? completed = null;
        bool hasPending;
        lock (_lifecycleGate)
        {
            if (_disposed) return frame;
            if (_pending is { IsCompleted: true })
            {
                completed = _pending;
                _pending = null;
            }
            hasPending = _pending != null;
        }

        if (completed != null)
        {
            bool success;
            try
            {
                success = completed.GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                success = false;
                _lastError = e.Message;
                _log.LogError(e, "Background segmentation task faulted");
            }
            bool discard = _discardPending;
            _discardPending = false;
            if (settings.BackgroundBlur && !discard && success)
            {
                (_front, _back) = (_back, _front);
                if (!_hasMask)
                    _log.LogInformation("Background blur active ({Width}x{Height})", _size.Width, _size.Height);
                _hasMask = true;
            }
            if (!success)
            {
                _hasMask = false;
                if (settings.BackgroundBlur && !discard)
                {
                    _failed = true;
                    NotifyError(_lastError ?? "Background segmentation failed.");
                }
            }
        }

        if (!settings.BackgroundBlur)
        {
            if (_wasEnabled)
            {
                _log.LogInformation("Background blur disabled");
                _wasEnabled = false;
            }
            _hasMask = false;
            _discardPending = hasPending;
            _failed = false;
            _lastError = null;
            Interlocked.Exchange(ref _errorReported, 0);
            return frame;
        }

        if (!_wasEnabled)
        {
            _wasEnabled = true;
            _log.LogInformation("Background blur enabled ({Width}x{Height}, strength {Strength})", _size.Width, _size.Height, settings.BlurStrength);
        }

        if (_failed) return frame;

        if (frame.Length != _size.FrameBytes)
        {
            FailSync(new ArgumentException($"Frame size mismatch: expected {_size.FrameBytes} bytes for {_size}, got {frame.Length}."));
            return frame;
        }

        try
        {
            var now = Stopwatch.GetTimestamp();
            if (!hasPending && now >= _next)
            {
                lock (_lifecycleGate)
                {
                    if (_disposed) return frame;
                    if (_pending == null)
                    {
                        PackRgb(frame, _size, _rgb);
                        _pending = Task.Run(Infer);
                        _next = now + Stopwatch.Frequency / 15;
                    }
                }
            }
            return _hasMask ? _compositor.Apply(frame, _front, settings.BlurStrength) : frame;
        }
        catch (Exception e)
        {
            FailSync(e);
            return frame;
        }
    }

    private bool Infer()
    {
        try
        {
            if (_model is null)
            {
                _model = _create() ?? throw new InvalidOperationException("Background segmenter factory returned null.");
            }
            _model.Predict(_rgb, _prediction);
            for (int i = 0; i < Pixels; i++)
            {
                float p = _prediction[i];
                _lowMask[i] = float.IsFinite(p) ? (byte)Math.Clamp(p * 255f + 0.5f, 0f, 255f) : (byte)0;
            }
            SmoothMask(_lowMask, _smoothMask, MaskWidth, MaskHeight);
            _scale.Resize(_lowMask, _back, 1);
            return true;
        }
        catch (Exception e)
        {
            _log.LogError(e, "Background segmentation failed; disabling background blur");
            _lastError = e.Message;
            try { _model?.Dispose(); } catch (Exception disposeEx) { _log.LogWarning(disposeEx, "Failed to dispose background segmenter after error"); }
            _model = null;
            if (!Volatile.Read(ref _disposed) && !_discardPending)
                NotifyError(e.Message);
            return false;
        }
    }

    private void FailSync(Exception e)
    {
        _log.LogError(e, "Background blur processing failed; disabling background blur");
        _hasMask = false;
        _failed = true;
        _lastError = e.Message;
        NotifyError(e.Message);
    }

    private void NotifyError(string reason)
    {
        if (Interlocked.Exchange(ref _errorReported, 1) != 0) return;
        try { _onError?.Invoke(reason); }
        catch (Exception e) { _log.LogWarning(e, "Blur error callback failed"); }
    }

    internal static void PackRgb(ReadOnlySpan<byte> frame, FrameSize size, Span<float> rgb)
    {
        if (size.Width <= 0 || size.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(size), "Frame size dimensions must be positive.");
        if (frame.Length < size.FrameBytes)
            throw new ArgumentException($"Expected at least {size.FrameBytes} frame bytes, got {frame.Length}.", nameof(frame));
        if (rgb.Length < 3 * Pixels)
            throw new ArgumentException($"Expected at least {3 * Pixels} RGB floats, got {rgb.Length}.", nameof(rgb));

        if (size.Width >= 2 * MaskWidth && size.Height >= 2 * MaskHeight)
        {
            const float inv = 1f / (4f * 255f);
            for (int y = 0; y < MaskHeight; y++)
            {
                int y0 = (int)((4L * y + 1) * size.Height / (4L * MaskHeight));
                int y1 = Math.Min(size.Height - 1, (int)((4L * y + 3) * size.Height / (4L * MaskHeight)));
                int row0 = y0 * size.Width, row1 = y1 * size.Width;
                for (int x = 0; x < MaskWidth; x++)
                {
                    int x0 = (int)((4L * x + 1) * size.Width / (4L * MaskWidth));
                    int x1 = Math.Min(size.Width - 1, (int)((4L * x + 3) * size.Width / (4L * MaskWidth)));
                    int i00 = 3 * (row0 + x0), i01 = 3 * (row0 + x1);
                    int i10 = 3 * (row1 + x0), i11 = 3 * (row1 + x1);
                    int pixel = y * MaskWidth + x;
                    rgb[pixel] = (frame[i00 + 2] + frame[i01 + 2] + frame[i10 + 2] + frame[i11 + 2]) * inv;
                    rgb[Pixels + pixel] = (frame[i00 + 1] + frame[i01 + 1] + frame[i10 + 1] + frame[i11 + 1]) * inv;
                    rgb[2 * Pixels + pixel] = (frame[i00] + frame[i01] + frame[i10] + frame[i11]) * inv;
                }
            }
            return;
        }

        for (int y = 0; y < MaskHeight; y++)
        {
            int srcY = (int)((2L * y + 1) * size.Height / (2L * MaskHeight));
            int row = srcY * size.Width;
            for (int x = 0; x < MaskWidth; x++)
            {
                int srcX = (int)((2L * x + 1) * size.Width / (2L * MaskWidth));
                int index = 3 * (row + srcX);
                int pixel = y * MaskWidth + x;
                rgb[pixel] = frame[index + 2] / 255f;
                rgb[Pixels + pixel] = frame[index + 1] / 255f;
                rgb[2 * Pixels + pixel] = frame[index] / 255f;
            }
        }
    }

    /// <summary>Gentle separable [1, 2, 1]/4 Gaussian smoothing on the low-res mask to remove single-pixel stair-stepping before upsampling.</summary>
    internal static void SmoothMask(byte[] mask, byte[] scratch, int width, int height)
    {
        if (width < 2 || height < 2) return;
        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            scratch[row] = (byte)((3 * mask[row] + mask[row + 1] + 2) >> 2);
            for (int x = 1; x < width - 1; x++)
                scratch[row + x] = (byte)((mask[row + x - 1] + 2 * mask[row + x] + mask[row + x + 1] + 2) >> 2);
            scratch[row + width - 1] = (byte)((mask[row + width - 2] + 3 * mask[row + width - 1] + 2) >> 2);
        }
        for (int y = 0; y < height; y++)
        {
            int prev = Math.Max(0, y - 1) * width;
            int curr = y * width;
            int next = Math.Min(height - 1, y + 1) * width;
            for (int x = 0; x < width; x++)
                mask[curr + x] = (byte)((scratch[prev + x] + 2 * scratch[curr + x] + scratch[next + x] + 2) >> 2);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task<bool>? pending;
        lock (_lifecycleGate)
        {
            if (_disposed) return;
            _disposed = true;
            pending = _pending;
            _pending = null;
        }
        if (pending != null)
        {
            try { await pending.ConfigureAwait(false); }
            catch (Exception e) { _log.LogWarning(e, "Pending background segmentation failed during disposal"); }
        }
        if (_model is { } model)
        {
            _model = null;
            try { model.Dispose(); }
            catch (Exception e) { _log.LogWarning(e, "Failed to dispose background segmenter"); }
        }
    }
}
