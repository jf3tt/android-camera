using System.Diagnostics;
using AndroidCamera.Core;
using AndroidCamera.Core.Abstractions;
using AndroidCamera.Core.Video;
using AndroidCamera.Infrastructure.Processes;
using Microsoft.Extensions.Logging;

namespace AndroidCamera.Infrastructure.Decoding;

/// <summary>
/// Finds ffmpeg.exe: %ANDROIDCAMERA_FFMPEG%, next to the executable, inside the
/// bundle, then on PATH.
/// </summary>
public sealed class FFmpegLocator(string? runtimeDirectory, Func<string, string?>? getEnv = null, string? appDirectory = null)
{
    private readonly Func<string, string?> _env = getEnv ?? Environment.GetEnvironmentVariable;

    public string Find()
    {
        var candidates = new List<string>();
        if (_env("ANDROIDCAMERA_FFMPEG") is { Length: > 0 } fromEnv) candidates.Add(fromEnv);
        candidates.Add(Path.Combine(appDirectory ?? AppContext.BaseDirectory, "ffmpeg.exe"));
        if (runtimeDirectory is not null) candidates.Add(Path.Combine(runtimeDirectory, "ffmpeg.exe"));
        foreach (var c in candidates)
            if (File.Exists(c)) return c;
        foreach (var dir in (_env("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(dir.Trim('"'), "ffmpeg.exe");
                if (File.Exists(p)) return p;
            }
            catch (ArgumentException) { /* invalid PATH entry */ }
        }
        throw CameraException.Of(CameraError.NoFFmpeg);
    }
}

/// <summary>Decodes with an external ffmpeg: compressed video in, raw BGR24 frames out.</summary>
public sealed class FFmpegDecoder(FFmpegLocator locator, ILogger<FFmpegDecoder> log) : IVideoDecoder
{
    public void EnsureAvailable(Preferences preferences) => locator.Find();

    internal static List<string> BuildArguments(DecoderInput input, Preferences p, FrameSize size)
    {
        List<string> args =
        [
            "-hide_banner", "-nostats", "-loglevel", "error", "-probesize", "32", "-analyzeduration", "0",
            "-fpsprobesize", "0", "-threads", "1", "-flags", "low_delay",
        ];
        if (input.Stream is null && input.Packets is null) args.Add("-nostdin");
        switch (input.Kind)
        {
            case DecoderInputKind.H264Stream:
            case DecoderInputKind.ScrcpyVideo:
                args.AddRange(["-protocol_whitelist", "pipe", "-f", "h264", "-i", "pipe:0"]);
                break;
            case DecoderInputKind.RtspUrl:
                args.AddRange(["-protocol_whitelist", "rtsp,rtp,udp,tcp,tls", "-rtsp_transport", "tcp", "-timeout", "8000000", "-i", input.Address!]);
                break;
            case DecoderInputKind.MjpegUrl:
                args.AddRange(["-protocol_whitelist", "http,https,tcp,tls", "-rw_timeout", "8000000", "-f", "mpjpeg", "-i", input.Address!]);
                break;
        }
        args.AddRange(["-map", "0:v:0", "-an", "-vf", p.BuildFilters(size), "-pix_fmt", "bgr24",
            "-fps_mode", "passthrough", "-threads", "1", "-flush_packets", "1", "-f", "rawvideo", "pipe:1"]);
        return args;
    }

    public async Task DecodeAsync(DecoderInput input, Preferences preferences, FrameSize size, FrameOutput output, CameraError failure, CancellationToken ct)
    {
        var ffmpeg = locator.Find();
        var args = BuildArguments(input, preferences, size);
        // The scrcpy stream is unwrapped to plain H.264 here; the same packet reader may already have served another decoder.
        var source = input.Stream;
        if (input.Kind == DecoderInputKind.ScrcpyVideo)
            source = new ScrcpyAnnexBStream(input.Packets ?? new ScrcpyPacketSource(input.Stream!), input.Replay);
        using var process = ProcessRunner.StartHidden(ffmpeg, args, redirectInput: source is not null);
        var stderr = new TailBuffer(4096);
        var redact = Redactor(input.Address);
        process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            var line = redact(e.Data);
            stderr.AppendLine(line);
            log.LogWarning("ffmpeg: {Line}", line.Trim());
        };
        process.BeginErrorReadLine();
        using var killOnCancel = ct.Register(() => ProcessRunner.Kill(process));

        // The input is copied by our own task, so waiting for ffmpeg never depends on the network connection closing.
        Task? pump = null;
        if (source is not null)
        {
            pump = Task.Run(async () =>
            {
                try
                {
                    await source.CopyToAsync(process.StandardInput.BaseStream, ct).ConfigureAwait(false);
                    process.StandardInput.Close();
                }
                catch (Exception) { /* ffmpeg exited or the connection broke: the read loop reports it */ }
            }, CancellationToken.None);
        }

        try
        {
            var frame = new byte[size.FrameBytes];
            var stdout = process.StandardOutput.BaseStream;
            while (true)
            {
                try
                {
                    await stdout.ReadExactlyAsync(frame, ct).ConfigureAwait(false);
                }
                catch (Exception e) when (e is EndOfStreamException or IOException or ObjectDisposedException or OperationCanceledException)
                {
                    ct.ThrowIfCancellationRequested();
                    await FinishAsync(process, TimeSpan.FromSeconds(2)).ConfigureAwait(false); // collect ffmpeg's last words
                    var line = stderr.LastLine();
                    throw line != "" ? CameraException.WithLine(failure, line) : CameraException.Of(failure);
                }
                output.Deliver(frame);
            }
        }
        finally
        {
            await FinishAsync(process, TimeSpan.Zero).ConfigureAwait(false);
            if (pump is not null) await pump.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// ffmpeg repeats the input address in its errors; this removes the user name and password from such a line
    /// before it reaches the log or the window.
    /// </summary>
    internal static Func<string, string> Redactor(string? address)
    {
        if (address is null || !StreamUrl.TryParse(address, out var url) || !url.HasUserInfo) return line => line;
        var full = url.ToString();
        var safe = url.WithoutUserInfo().ToString();
        var prefix = url.Scheme.Length + "://".Length;
        var userInfo = full.Substring(prefix, full.Length - safe.Length); // "user:password@" as ffmpeg was given it
        return userInfo.Length > 1
            ? line => line.Replace(address, safe, StringComparison.Ordinal).Replace(userInfo, "", StringComparison.Ordinal)
            : line => line.Replace(address, safe, StringComparison.Ordinal);
    }

    /// <summary>Lets ffmpeg exit on its own for up to <paramref name="grace"/>, then kills it.</summary>
    private static async Task FinishAsync(Process process, TimeSpan grace)
    {
        if (!process.HasExited)
        {
            using var cts = new CancellationTokenSource(grace);
            try { await process.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { ProcessRunner.Kill(process); }
        }
        try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } catch (InvalidOperationException) { }
    }
}
