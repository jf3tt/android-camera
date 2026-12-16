using AndroidCamera.Core.Video;
using Microsoft.Extensions.Logging;

namespace AndroidCamera.Core;

public sealed partial class CameraController
{
    /// <summary>Raised when stabilization was disabled after an error. The stream continues.</summary>
    public event Action<string>? StabilizationFailed;

    internal void ReportStabilizationFailed(string reason)
    {
        try { StabilizationFailed?.Invoke(reason); }
        catch (Exception e) { _log.LogWarning(e, "Image stabilization notice failed"); }
        _ = DisableStabilizationAsync();
    }

    private async Task DisableStabilizationAsync()
    {
        try
        {
            await UpdateAsync(p => p.ImageStabilization ? p with { ImageStabilization = false } : p).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Could not save disabling image stabilization; turning it off in memory");
            lock (_settingsGate)
            {
                if (!_settings.ImageStabilization) return;
                _settings = _settings with { ImageStabilization = false };
            }
            Interlocked.Increment(ref _settingsSeq);
        }
    }
}

public sealed partial class FrameOutput
{
    private ImageStabilizer? _stabilizer;
    private CropScaler? _cropScaler;
    private bool _stabilizationFailed;

    internal ReadOnlySpan<byte> CropFrame(ReadOnlySpan<byte> frame, Preferences settings)
    {
        var framing = FramingCrop(frame, settings);
        if (!settings.ImageStabilization)
        {
            _stabilizer = null;
            _stabilizationFailed = false;
        }
        else if (!_stabilizationFailed)
        {
            try
            {
                _stabilizer ??= new ImageStabilizer(Size);
                var (source, destination) = _stabilizer.Crop(frame, PictureSettings.From(settings), framing);
                return (_cropScaler ??= new CropScaler(Size)).Apply(frame, source, destination);
            }
            catch (Exception e)
            {
                _stabilizer = null;
                _stabilizationFailed = true;
                _camera.Log.LogWarning(e, "Image stabilization failed and was turned off");
                _camera.ReportStabilizationFailed(e.Message);
            }
        }

        if (framing.IsFull(Size)) return frame;
        try
        {
            return (_cropScaler ??= new CropScaler(Size)).Apply(frame, framing);
        }
        catch (Exception e)
        {
            _camera.Log.LogError(e, "Auto framing crop failed on the frame thread");
            _framing?.Fail(e.Message);
            return frame;
        }
    }
}
