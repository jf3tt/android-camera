using AndroidCamera.Core.Video;

namespace AndroidCamera.ViewModels;

/// <summary>Auto framing's status and failures, for the panel.</summary>
public sealed partial class CameraSession
{
    private Action<string>? _autoFramingFailed;
    private int _forwardingAutoFraming;

    /// <summary>What auto framing is doing in the running stream.</summary>
    public AutoFramingStatus AutoFramingStatus => _camera.AutoFramingStatus;

    /// <summary>Raised on the UI thread when auto framing failed and was turned off; the text says why.</summary>
    public event Action<string>? AutoFramingFailed
    {
        add
        {
            if (Interlocked.Exchange(ref _forwardingAutoFraming, 1) == 0) _camera.AutoFramingFailed += OnAutoFramingFailed;
            _autoFramingFailed += value;
        }
        remove => _autoFramingFailed -= value;
    }

    private void OnAutoFramingFailed(string reason) => _ui.Post(() => _autoFramingFailed?.Invoke(reason));
}
