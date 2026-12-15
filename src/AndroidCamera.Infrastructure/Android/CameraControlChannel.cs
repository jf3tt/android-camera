using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using AndroidCamera.Core;
using Microsoft.Extensions.Logging;

namespace AndroidCamera.Infrastructure.Android;

/// <summary>
/// The scrcpy control socket, used for one message that our server patch adds (third_party/scrcpy): set the camera's white
/// balance and focus while it streams, without reconfiguring the capture session or restarting the encoder. The message is
/// the type byte <see cref="TypeSetCameraControls"/>, a big-endian 32-bit length and the UTF-8 text <c>awb=… af=…</c> with the
/// values of the server's <c>camera_awb</c> and <c>camera_af</c> options.
/// </summary>
internal sealed class CameraControlChannel : IDisposable
{
    public const byte TypeSetCameraControls = 96;

    private readonly TcpClient _client;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string _last;

    private CameraControlChannel(TcpClient client, string started) => (_client, _last) = (client, started);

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
            return new CameraControlChannel(client, Text(started));
        }
        catch (Exception e) when (e is SocketException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            client.Dispose();
            log.LogWarning(e, "No control connection to the scrcpy server; white balance and focus changes will restart the stream");
            return null;
        }
    }

    /// <summary>The message text for these settings.</summary>
    public static string Text(Preferences p) => $"awb={p.ServerWhiteBalance} af={p.ServerFocus}";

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

    /// <summary>Sends white balance and focus from <paramref name="p"/> unless the camera has them already.</summary>
    public async Task SendAsync(Preferences p)
    {
        var text = Text(p);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (text == _last) return;
            await _client.GetStream().WriteAsync(Encode(text)).ConfigureAwait(false);
            _last = text;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _client.Dispose();
}
