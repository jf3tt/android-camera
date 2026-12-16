using System.Net.Sockets;
using System.Security.Cryptography;
using AndroidCamera.Core;
using AndroidCamera.Core.Abstractions;
using AndroidCamera.Infrastructure.Processes;
using Microsoft.Extensions.Logging;

namespace AndroidCamera.Infrastructure.Android;

/// <summary>An Android phone over USB: the scrcpy server (camera source, raw H.264) reached through an adb forward.</summary>
public sealed class AndroidSource(AdbClient adb, ScrcpyLocation scrcpy, IVideoDecoder decoder, ILogger<AndroidSource> log)
{
    public async Task RunAsync(Preferences p, FrameOutput output, CancellationToken ct)
    {
        output.LiveCameraControls = true; // camera controls follow over the control socket once the server reports its capabilities
        string state;
        try
        {
            state = await adb.RunAdbAsync(ct, "get-state").ConfigureAwait(false);
        }
        catch (AdbException e)
        {
            throw CameraException.WithDetail(CameraError.NoAndroid, e.Message);
        }
        if (state != "device") throw CameraException.WithDetail(CameraError.NoAndroid, $"state: {state}");

        var nonce = RandomNumberGenerator.GetBytes(4);
        nonce[0] &= 0x7f; // scid is a positive 31-bit number
        var id = Convert.ToHexStringLower(nonce);
        var jar = $"/data/local/tmp/AndroidCamera-{id}.jar";
        try
        {
            await adb.RunAdbAsync(ct, "push", scrcpy.ServerFile, jar).ConfigureAwait(false);
            var port = await adb.RunAdbAsync(ct, "forward", "tcp:0", $"localabstract:scrcpy_{id}").ConfigureAwait(false);
            try
            {
                await StreamAsync(p, output, id, jar, port, ct).ConfigureAwait(false);
            }
            finally
            {
                await adb.CleanupAsync("forward", "--remove", $"tcp:{port}").ConfigureAwait(false);
            }
        }
        finally
        {
            // The bracket keeps pkill's pattern from matching the shell running it.
            await adb.CleanupAsync("shell", $"rm -f {jar}; pkill -f '[s]cid={id}' || true").ConfigureAwait(false);
        }
    }

    private async Task StreamAsync(Preferences p, FrameOutput output, string id, string jar, string port, CancellationToken ct)
    {
        string[] serverArgs =
        [
            "shell", $"CLASSPATH={jar}", "app_process", "/", "com.genymobile.scrcpy.Server", ScrcpyLocation.Version,
            $"scid={id}", "tunnel_forward=true", "video_source=camera", CameraArg(p), $"camera_size={p.Size}",
            $"camera_fps={p.FPS}", $"video_bit_rate={p.Rate * 1_000_000}",
            // control=true: camera control changes go over the control socket (CameraControlChannel)
            "audio=false", "control=true", "send_device_meta=false", "send_dummy_byte=true", "cleanup=false",
            .. CameraControlArgs(p),
        ];
        using var server = adb.StartAdb(serverArgs);
        var serverLog = new TailBuffer(4096);
        var capabilities = new TaskCompletionSource<CameraCapabilities>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            serverLog.AppendLine(line);
            log.LogInformation("scrcpy-server: {Line}", line.Trim());
            if (CameraCapabilities.TryParse(line) is { } caps)
            {
                capabilities.TrySetResult(caps);
                output.ReportCapabilities(caps);
            }
        }
        server.OutputDataReceived += (_, e) => OnLine(e.Data);
        server.ErrorDataReceived += (_, e) => OnLine(e.Data);
        server.BeginOutputReadLine();
        server.BeginErrorReadLine();
        var serverExited = server.WaitForExitAsync(CancellationToken.None);
        try
        {
            TcpClient client;
            try
            {
                client = await ConnectServerAsync($"127.0.0.1:{port}", serverExited, ct).ConfigureAwait(false);
            }
            catch (CameraException e) when (e.Kind == CameraError.NoStream)
            {
                var line = serverLog.LastLine();
                throw line != "" ? CameraException.WithLine(CameraError.NoStream, line) : e;
            }
            using (client)
            {
                var stream = client.GetStream();
                using var closeOnCancel = ct.Register(() => client.Dispose());
                // The server accepts the control socket right after the video one, before it streams.
                using var control = await CameraControlChannel.ConnectAsync($"127.0.0.1:{port}", p, log, ct).ConfigureAwait(false);
                using var closeControlOnCancel = ct.Register(() => control?.Dispose());
                if (control is null) output.LiveCameraControls = false; // changes restart the stream instead
                try
                {
                    var decoding = decoder.DecodeAsync(new DecoderInput(DecoderInputKind.ScrcpyVideo, output.Counted(stream)),
                        p, output.Size, output, CameraError.AndroidStream, ct);
                    // A stock server keeps streaming even though it never announces the patched control protocol.
                    if (control is not null && await Task.WhenAny(capabilities.Task, decoding).ConfigureAwait(false) == capabilities.Task)
                    {
                        var caps = await capabilities.Task.ConfigureAwait(false);
                        Task SendCurrentAsync() => control.SendAsync(() => output.Settings, caps.SupportsExposureLock);
                        output.CameraControls = _ => SendCurrentAsync();
                        // An edit made before the channel was ready is sent now.
                        try { await SendCurrentAsync().ConfigureAwait(false); }
                        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
                        {
                            output.CameraControls = null;
                            output.LiveCameraControls = false;
                            log.LogWarning(e, "Could not initialize live camera controls");
                        }
                    }
                    await decoding.ConfigureAwait(false);
                }
                finally
                {
                    output.CameraControls = null;
                }
            }
        }
        finally
        {
            ProcessRunner.Kill(server);
            await serverExited.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Camera controls for our patched scrcpy server (third_party/scrcpy). Only non-default values are passed, so the
    /// default settings send exactly the stock command line (the stock server only warns about unknown options).
    /// </summary>
    internal static IEnumerable<string> CameraControlArgs(Preferences p)
    {
        if (p.WhiteBalance != WhiteBalanceChoice.Auto) yield return "camera_awb=" + p.ServerWhiteBalance;
        if (p.Focus != FocusChoice.Continuous) yield return "camera_af=" + p.ServerFocus;
        if (p.ExposureLocked) yield return "camera_ae=lock";
    }

    /// <summary>Selects a specific camera when one was chosen, otherwise the facing.</summary>
    internal static string CameraArg(Preferences p) => p.CameraID != "" ? "camera_id=" + p.CameraID : "camera_facing=" + p.Lens;

    /// <summary>
    /// Waits for the scrcpy server. <c>adb forward</c> accepts connections before the
    /// server listens, so readiness is the dummy byte the server sends.
    /// </summary>
    private static async Task<TcpClient> ConnectServerAsync(string address, Task serverExited, CancellationToken ct)
    {
        var colon = address.LastIndexOf(':');
        var host = address[..colon];
        var port = int.Parse(address[(colon + 1)..]);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var client = new TcpClient { NoDelay = true };
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(TimeSpan.FromSeconds(1));
                await client.ConnectAsync(host, port, attempt.Token).ConfigureAwait(false);
                var b = new byte[1];
                if (await client.GetStream().ReadAsync(b, attempt.Token).ConfigureAwait(false) == 1 && b[0] == 0)
                    return client;
            }
            catch (Exception e) when (e is SocketException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                // not ready yet
            }
            client.Dispose();
            ct.ThrowIfCancellationRequested();
            if (serverExited.IsCompleted) throw CameraException.Of(CameraError.NoStream);
            await Task.WhenAny(serverExited, Task.Delay(80, ct)).ConfigureAwait(false);
        }
        throw CameraException.Of(CameraError.NoStream);
    }
}
