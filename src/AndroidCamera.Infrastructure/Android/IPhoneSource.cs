using AndroidCamera.Core;
using AndroidCamera.Core.Abstractions;
using AndroidCamera.Core.Net;
using Microsoft.Extensions.Logging;

namespace AndroidCamera.Infrastructure.Android;

/// <summary>An iPhone streaming MJPEG or RTSP over Wi-Fi, or over USB through the Apple Mobile Device Service.</summary>
public sealed class IPhoneSource(IVideoDecoder decoder, ILoggerFactory loggers, string muxdAddress = UsbMuxTunnel.DefaultAddress)
{
    public async Task RunAsync(Preferences p, FrameOutput output, CancellationToken ct)
    {
        var url = StreamUrl.Parse(p.Endpoint);
        UsbMuxTunnel? tunnel = null;
        try
        {
            var address = url.ToString();
            if (p.Source == Sources.IOSUsb)
            {
                tunnel = await UsbMuxTunnel.OpenAsync(url, muxdAddress, loggers.CreateLogger<UsbMuxTunnel>(), ct).ConfigureAwait(false);
                address = url.WithAuthority(tunnel.LocalEndPoint.Address.ToString(), tunnel.LocalEndPoint.Port).ToString();
            }
            var kind = url.Scheme == "rtsp" ? DecoderInputKind.RtspUrl : DecoderInputKind.MjpegUrl;
            await decoder.DecodeAsync(new DecoderInput(kind, Address: address), p, output.Size, output, CameraError.IPhoneStream, ct).ConfigureAwait(false);
        }
        finally
        {
            if (tunnel is not null) await tunnel.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>Picks the source for the selected device. The decoder is checked first, as before.</summary>
public sealed class DeviceSource(AndroidSource android, IPhoneSource iphone, IVideoDecoder decoder) : IFrameSource
{
    public Task RunAsync(Preferences preferences, FrameOutput output, CancellationToken cancellationToken)
    {
        decoder.EnsureAvailable();
        return preferences.Source == Sources.Android
            ? android.RunAsync(preferences, output, cancellationToken)
            : iphone.RunAsync(preferences, output, cancellationToken);
    }
}
