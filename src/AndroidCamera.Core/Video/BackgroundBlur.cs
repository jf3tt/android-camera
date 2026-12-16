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
