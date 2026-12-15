using System.Diagnostics;
using AndroidCamera.Core;
using AndroidCamera.Core.Abstractions;
using AndroidCamera.Core.Video;
using Microsoft.Extensions.Logging;
using Vortice.MediaFoundation;

namespace AndroidCamera.Infrastructure.MediaFoundation;

/// <summary>
/// Decodes the Android H.264 stream with the Media Foundation H.264 decoder: DXVA on a D3D11 device when there is one,
/// the software decoder otherwise. With the GPU the picture also stays there until it is final: a D3D11 video processor
/// does the colour conversion, zoom, scaling with letterboxing and the picture adjustments, and only the small BGRA result
/// is read back for the virtual camera.
/// </summary>
public sealed class MediaFoundationDecoder(ILogger<MediaFoundationDecoder> log) : IProbeableDecoder
{
    private static readonly object Gate = new();
    private static bool _started;
    private static bool? _supported;

    /// <summary>How the last session decoded, for the log and the measurements: "DXVA D3D11 (adapter)" or "software".</summary>
    public string? LastMode { get; private set; }

    public bool IsSupported
    {
        get
        {
            lock (Gate)
            {
                if (_supported is { } known) return known;
                try
                {
                    EnsureStarted();
                    using var found = MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoDecoder, MftSyncAndSorted,
                        new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.H264 }, null);
                    _supported = found.Any();
                }
                catch (Exception e)
                {
                    log.LogWarning(e, "Media Foundation is not available");
                    _supported = false;
                }
                return _supported.Value;
            }
        }
    }

    private const uint MftSyncAndSorted = 0x1 | 0x40; // MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_SORTANDFILTER

    internal static void EnsureStarted()
    {
        lock (Gate)
        {
            if (_started) return;
            MediaFactory.MFStartup(false).CheckError();
            _started = true;
        }
    }

    public void EnsureAvailable(Preferences preferences)
    {
        if (!IsSupported) throw new CameraException(CameraError.Other, "Media Foundation cannot decode H.264 on this computer.");
    }

    public async Task DecodeAsync(DecoderInput input, Preferences preferences, FrameSize size, FrameOutput output, CameraError failure, CancellationToken ct)
    {
        if (input.Kind != DecoderInputKind.ScrcpyVideo || (input.Stream is null && input.Packets is null))
            throw new NotSupportedException("The Media Foundation decoder reads the scrcpy video stream.");
        var source = input.Packets ?? new ScrcpyPacketSource(input.Stream!);
        EnsureStarted();

        try
        {
            await DecodeLoopAsync(source, preferences, size, output, failure, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or SharpGen.Runtime.SharpGenException or InvalidDataException or NotSupportedException or InvalidOperationException)
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            throw new DecoderFailedException("Media Foundation decoding failed: " + e.Message, e);
        }
    }

    private async Task DecodeLoopAsync(ScrcpyPacketSource source, Preferences prefs, FrameSize outSize, FrameOutput output, CameraError failure, CancellationToken ct)
    {
        try { await source.ReadCodecAsync(ct).ConfigureAwait(false); }
        catch (Exception e) when (e is EndOfStreamException or IOException)
        {
            throw CameraException.Of(failure);
        }

        var frame = new byte[outSize.FrameBytes];
        DecoderSession? session = null;
        byte[]? config = null;
        (int Width, int Height) sessionSize = default;
        var packetsWithoutOutput = 0;
        long lastDelivered = Stopwatch.GetTimestamp();
        output.LivePicture = true; // the adjustments are read for every packet
        try
        {
            while (true)
            {
                VideoPacket? packet;
                try { packet = await source.ReadPacketAsync(ct).ConfigureAwait(false); }
                catch (Exception e) when (e is IOException or ObjectDisposedException or System.Net.Sockets.SocketException && !ct.IsCancellationRequested)
                {
                    packet = null;
                }
                ct.ThrowIfCancellationRequested();
                if (packet is null) throw CameraException.Of(failure); // the stream ended

                if (packet.IsSession)
                {
                    if (session is not null && (packet.Width != session.Width || packet.Height != session.Height))
                    {
                        log.LogInformation("The picture size changed to {Width}x{Height}; restarting the decoder", packet.Width, packet.Height);
                        session.Dispose();
                        session = null;
                        config = null; // the new size comes with its own parameter sets
                    }
                    sessionSize = (packet.Width, packet.Height);
                    continue;
                }
                if (packet.IsConfig)
                {
                    config = packet.Data;
                    if (SpsInfo.TryParse(H264.FindNal(packet.Data, H264.NalSps), out var sps) && session is not null)
                    {
                        if (sps.Width != session.Width || sps.Height != session.Height)
                        {
                            log.LogInformation("The picture size changed to {Width}x{Height}; restarting the decoder", sps.Width, sps.Height);
                            session.Dispose();
                            session = null;
                        }
                        else if (sps.Color != session.ColorSpace)
                        {
                            log.LogInformation("The stream's colour space changed to {Color}", sps.Color);
                            session.ColorSpace = sps.Color;
                        }
                    }
                    continue;
                }

                if (session is null)
                {
                    if (config is null) continue; // wait for the parameter sets
                    int w = sessionSize.Width, h = sessionSize.Height;
                    var color = YuvColorSpace.Default;
                    if (SpsInfo.TryParse(H264.FindNal(config, H264.NalSps), out var sps)) (w, h, color) = (sps.Width, sps.Height, sps.Color);
                    session = DecoderSession.Create(w, h, outSize, log, color);
                    LastMode = session.Description;
                    log.LogInformation("Media Foundation decoder: {Mode}, {Width}x{Height}, {Color}", session.Description, w, h, color);
                    packetsWithoutOutput = 0;
                }

                var data = packet.Data;
                if (packet.IsKeyFrame && config is not null && !H264.ContainsIdr(config)) // parameter sets in front of every key frame
                {
                    var joined = new byte[config.Length + data.Length];
                    config.CopyTo(joined, 0);
                    data.CopyTo(joined, config.Length);
                    data = joined;
                }

                // Late: another packet is already waiting. Keep decoding (the references are needed) but skip the conversion,
                // unless nothing has been shown for a while.
                var late = source.HasCompletePacketBuffered && Stopwatch.GetElapsedTime(lastDelivered) < TimeSpan.FromMilliseconds(250);
                var delivered = session.Decode(data, packet.PtsMicros, output.Picture, frame, late, f => output.Deliver(f));
                if (delivered) { lastDelivered = Stopwatch.GetTimestamp(); packetsWithoutOutput = 0; }
                else if (!late && ++packetsWithoutOutput > 120)
                    throw new DecoderFailedException("The decoder accepted 120 packets without producing a picture.");
            }
        }
        finally
        {
            output.LivePicture = false;
            session?.Dispose();
        }
    }
}
