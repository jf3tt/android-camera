using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace AndroidCamera.Core.Net;

/// <summary>
/// A tunnel to a TCP port on a USB-connected iPhone through usbmuxd, which on
/// Windows is the Apple Mobile Device Service listening on 127.0.0.1:27015.
/// </summary>
public sealed class UsbMuxTunnel : IAsyncDisposable
{
    public const string DefaultAddress = "127.0.0.1:27015";

    private const uint Version = 1;
    private const uint PlistType = 8;
    private const int HeaderSize = 16;
    private const int MaxMessage = 1 << 20;
    private static readonly TimeSpan DialTimeout = TimeSpan.FromSeconds(3);

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly HashSet<TcpClient> _conns = [];
    private readonly List<Task> _tasks = [];
    private readonly ILogger _log;
    private readonly string _muxd;
    private readonly long _device;
    private readonly int _port;
    private bool _closed;

    private UsbMuxTunnel(TcpListener listener, string muxd, long device, int port, ILogger log)
    {
        _listener = listener;
        _muxd = muxd;
        _device = device;
        _port = port;
        _log = log;
    }

    /// <summary>The loopback address clients connect to.</summary>
    public IPEndPoint LocalEndPoint => (IPEndPoint)_listener.LocalEndpoint;

    /// <summary>
    /// Exposes the stream port of the first USB-connected iPhone on a local listener.
    /// Dispose closes the listener and every tunnel it opened.
    /// </summary>
    public static async Task<UsbMuxTunnel> OpenAsync(StreamUrl url, string muxd, ILogger log, CancellationToken ct)
    {
        var device = await FindIPhoneAsync(muxd, ct).ConfigureAwait(false);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var tunnel = new UsbMuxTunnel(listener, muxd, device, url.EffectivePort, log);
        tunnel._tasks.Add(Task.Run(tunnel.AcceptLoopAsync, CancellationToken.None));
        return tunnel;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch
            {
                return; // the listener was stopped
            }
            lock (_gate)
            {
                if (_closed) { client.Dispose(); return; }
                _conns.Add(client);
                _tasks.Add(Task.Run(() => ServeAsync(client)));
            }
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        TcpClient? phone = null;
        try
        {
            phone = await DialDeviceAsync(_muxd, _device, _port, _cts.Token).ConfigureAwait(false);
            lock (_gate)
            {
                if (_closed) return;
                _conns.Add(phone);
            }
            await PipeAsync(client.GetStream(), phone.GetStream(), _cts.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (!_cts.IsCancellationRequested)
        {
            _log.LogWarning(e, "usbmux: tunnel to the phone failed");
        }
        catch (OperationCanceledException) { }
        finally
        {
            lock (_gate)
            {
                _conns.Remove(client);
                if (phone is not null) _conns.Remove(phone);
            }
            client.Dispose();
            phone?.Dispose();
        }
    }

    /// <summary>Copies both ways and returns when either side is finished.</summary>
    private static async Task PipeAsync(Stream a, Stream b, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var t1 = a.CopyToAsync(b, cts.Token);
        var t2 = b.CopyToAsync(a, cts.Token);
        await Task.WhenAny(t1, t2).ConfigureAwait(false);
        await cts.CancelAsync().ConfigureAwait(false);
        try { await Task.WhenAll(t1, t2).ConfigureAwait(false); } catch { /* the other direction was cancelled or reset */ }
    }

    public async ValueTask DisposeAsync()
    {
        List<TcpClient> conns;
        Task[] tasks;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            conns = [.. _conns];
            tasks = [.. _tasks];
        }
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        foreach (var c in conns) c.Dispose();
        try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { /* best effort */ }
        _cts.Dispose();
    }

    // ---- usbmuxd protocol ----

    internal static async Task<long> FindIPhoneAsync(string muxd, CancellationToken ct)
    {
        Dictionary<string, object?> reply;
        try
        {
            using var conn = await DialAsync(muxd, ct).ConfigureAwait(false);
            reply = await RequestAsync(conn.GetStream(), new() { ["MessageType"] = "ListDevices" }, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is SocketException or IOException or OperationCanceledException or TimeoutException)
        {
            throw CameraException.WithDetail(CameraError.NoIPhone, e.Message);
        }
        catch (Exception e) when (e is FormatException or InvalidDataException)
        {
            throw new CameraException(CameraError.Other, "usbmux ListDevices: " + e.Message, e);
        }
        if (reply.GetValueOrDefault("DeviceList") is List<object?> list)
        {
            foreach (var item in list)
            {
                if (item is not Dictionary<string, object?> entry) continue;
                var props = entry.GetValueOrDefault("Properties") as Dictionary<string, object?>;
                if (!Equals(props?.GetValueOrDefault("ConnectionType"), "USB")) continue;
                if (props!.GetValueOrDefault("DeviceID") is long id) return id;
                if (entry.GetValueOrDefault("DeviceID") is long id2) return id2;
            }
        }
        throw CameraException.Of(CameraError.NoIPhone);
    }

    internal static async Task<TcpClient> DialDeviceAsync(string muxd, long device, int port, CancellationToken ct)
    {
        var conn = await DialAsync(muxd, ct).ConfigureAwait(false);
        try
        {
            var reply = await RequestAsync(conn.GetStream(), new()
            {
                ["MessageType"] = "Connect",
                ["DeviceID"] = device,
                ["PortNumber"] = (long)(port & 0xff) << 8 | (long)(port >> 8 & 0xff), // network byte order
            }, ct).ConfigureAwait(false);
            if (reply.GetValueOrDefault("Number") is long n && n != 0)
                throw new IOException($"phone refused connection to port {port} (code {n})");
            return conn; // from here on the socket is a raw tunnel to the phone
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private static async Task<TcpClient> DialAsync(string muxd, CancellationToken ct)
    {
        var colon = muxd.LastIndexOf(':');
        var host = muxd[..colon];
        var port = int.Parse(muxd[(colon + 1)..]);
        var client = new TcpClient { NoDelay = true };
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(DialTimeout);
            await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return client;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            client.Dispose();
            throw new TimeoutException("usbmuxd did not answer");
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    internal static async Task<Dictionary<string, object?>> RequestAsync(Stream s, Dictionary<string, object?> message, CancellationToken ct)
    {
        message["ClientVersionString"] = "AndroidCamera";
        message["ProgName"] = "AndroidCamera";
        message["kLibUSBMuxVersion"] = 3L;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(DialTimeout);
        try
        {
            await SendAsync(s, 1, Plist.Encode(message), cts.Token).ConfigureAwait(false);
            return await ReceiveAsync(s, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("usbmuxd did not answer");
        }
    }

    internal static async Task SendAsync(Stream s, uint tag, byte[] body, CancellationToken ct)
    {
        var buf = new byte[HeaderSize + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0), (uint)buf.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), Version);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8), PlistType);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12), tag);
        body.CopyTo(buf, HeaderSize);
        await s.WriteAsync(buf, ct).ConfigureAwait(false);
    }

    internal static async Task<Dictionary<string, object?>> ReceiveAsync(Stream s, CancellationToken ct)
    {
        var hdr = new byte[HeaderSize];
        await s.ReadExactlyAsync(hdr, ct).ConfigureAwait(false);
        var size = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(0));
        if (size < HeaderSize || size > MaxMessage) throw new InvalidDataException($"usbmux: bad message size {size}");
        var type = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(8));
        if (type != PlistType) throw new InvalidDataException($"usbmux: unexpected message type {type}");
        var body = new byte[size - HeaderSize];
        await s.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        return Plist.Decode(body) as Dictionary<string, object?> ?? throw new InvalidDataException("usbmux: reply is not a dictionary");
    }
}
