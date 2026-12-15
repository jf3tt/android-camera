using AndroidCamera.Core;
using AndroidCamera.Core.Abstractions;

namespace AndroidCamera.Infrastructure.Android;

/// <summary>Picks the source for the selected device. The decoder is checked first, as before.</summary>
public sealed class DeviceSource(AndroidSource android, IPhoneSource iphone, IVideoDecoder decoder) : IFrameSource
{
    public Task RunAsync(Preferences preferences, FrameOutput output, CancellationToken cancellationToken)
    {
        decoder.EnsureAvailable(preferences);
        return preferences.Source == Sources.Android
            ? android.RunAsync(preferences, output, cancellationToken)
            : iphone.RunAsync(preferences, output, cancellationToken);
    }
}
