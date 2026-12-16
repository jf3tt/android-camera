using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using AndroidCamera.Core;
using Microsoft.Extensions.Logging;

namespace AndroidCamera.Infrastructure.Android;

/// <summary>
/// Sends camera controls without reconfiguring the capture session or restarting the encoder. The message is the type byte
/// <see cref="TypeSetCameraControls"/>, a big-endian 32-bit length and UTF-8 text with the camera option values.
/// </summary>
internal sealed class CameraControlChannel : IDisposable
{
    public const byte TypeSetCameraControls = 96;

    private readonly TcpClient _client;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Preferences _last;

    private CameraControlChannel(TcpClient client, Preferences started) => (_client, _last) = (client, started);

    /// <summary>Opens the control socket; null (logged) when that fails, so the stream goes on without live changes.</summary>
    /// <param name="started">The settings the server was started with.</param>
    public static async Task<CameraControlChannel?> ConnectAsync(string address, Preferences started, ILogger log, CancellationToken ct)
    {
        var colon = address.LastIndexOf(':');
        var client = new TcpClient { NoDelay = true };
        try
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(TimeSpan.FromSeconds(3));
            await client.ConnectAsync(address[..colon], int.Parse(address[(colon + 1)..]), attempt.Token).ConfigureAwait(false);
            return new CameraControlChannel(client, started);
        }
        catch (Exception e) when (e is SocketException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            client.Dispose();
            log.LogWarning(e, "No control connection to the scrcpy server; camera control changes will restart the stream");
            return null;
        }
    }

    /// <summary>The message text for these settings.</summary>
    public static string Text(Preferences p, bool supportsExposureLock)
    {
        var text = $"awb={p.ServerWhiteBalance} af={p.ServerFocus}";
        return supportsExposureLock ? text + (p.ExposureLocked ? " ae=lock" : " ae=auto") : text;
    }

    /// <summary>The bytes sent for a message text.</summary>
    public static byte[] Encode(string text)
    {
        var payload = Encoding.UTF8.GetBytes(text);
        var message = new byte[5 + payload.Length];
        message[0] = TypeSetCameraControls;
        BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(1), payload.Length);
        payload.CopyTo(message, 5);
        return message;
    }

    /// <summary>Sends the latest settings after taking the write lock, unless the camera has them already.</summary>
    public async Task SendAsync(Func<Preferences> settings, bool supportsExposureLock)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var current = settings();
            var text = Text(current, supportsExposureLock);
            if (text == Text(_last, supportsExposureLock)) return;
            await _client.GetStream().WriteAsync(Encode(text)).ConfigureAwait(false);
            _last = current;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _client.Dispose();
}
