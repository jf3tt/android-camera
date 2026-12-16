using AndroidCamera.Core.Video;
using Microsoft.Extensions.Logging;

namespace AndroidCamera.Core;

/// <summary>Auto framing: the face detector, its status, and turning it off when it fails.</summary>
public sealed partial class CameraController
{
    /// <summary>Creates the face detector auto framing uses; without one, auto framing does nothing. Set once at startup.</summary>
    public Func<IFaceDetector>? CreateFaceDetector { get; set; }

    /// <summary>Raised (any thread) when auto framing failed and is being turned off; the text says why. The stream continues.</summary>
    public event Action<string>? AutoFramingFailed;

    /// <summary>What auto framing is doing in the running stream.</summary>
    public AutoFramingStatus AutoFramingStatus => Volatile.Read(ref _output)?.FramingStatus ?? AutoFramingStatus.Off;

    /// <summary>Called on the frame thread: tells the app, then turns the setting off without blocking the frame.</summary>
    internal void ReportAutoFramingFailed(string reason)
    {
        try { AutoFramingFailed?.Invoke(reason); }
        catch (Exception e) { _log.LogWarning(e, "Auto framing error callback failed"); }
        _ = Task.Run(TurnOffAutoFramingAsync);
    }

    private async Task TurnOffAutoFramingAsync()
    {
        try
        {
            await UpdateAsync(p => p.AutoFraming ? p with { AutoFraming = false } : p).ConfigureAwait(false);
            _log.LogInformation("Auto framing setting turned off after the error");
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Could not save auto framing as off; turning it off for this session only");
            lock (_settingsGate)
            {
                if (!_settings.AutoFraming) return;
                _settings = _settings with { AutoFraming = false };
            }
            Interlocked.Increment(ref _settingsSeq);
        }
    }
}

public sealed partial class FrameOutput
{
    private AutoFraming? _framing;
    private bool _framingInitFailed;

    internal AutoFramingStatus FramingStatus => Volatile.Read(ref _framing)?.Status ?? AutoFramingStatus.Off;

    /// <summary>Applies auto framing (created the first time it is turned on in this run). Frame thread only.</summary>
    private CropRect FramingCrop(ReadOnlySpan<byte> frame, Preferences settings)
    {
        var framing = _framing;
        if (framing == null)
        {
            if (!settings.AutoFraming) _framingInitFailed = false;
            if (!settings.AutoFraming || _framingInitFailed || _camera.CreateFaceDetector is not { } create) return CropRect.Full(Size);
            try
            {
                framing = new AutoFraming(Size, create, _camera.Log, _camera.ReportAutoFramingFailed);
            }
            catch (Exception e)
            {
                _framingInitFailed = true;
                _camera.Log.LogError(e, "Failed to initialize auto framing");
                _camera.ReportAutoFramingFailed(e.Message);
                return CropRect.Full(Size);
            }
            Volatile.Write(ref _framing, framing);
        }
        return framing.GetCrop(frame, settings);
    }

    /// <summary>Stops the detection thread once the source run has ended.</summary>
    internal void ReleaseFraming() => Interlocked.Exchange(ref _framing, null)?.Dispose();
}
