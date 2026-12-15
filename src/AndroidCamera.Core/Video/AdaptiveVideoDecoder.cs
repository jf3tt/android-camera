using AndroidCamera.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace AndroidCamera.Core.Video;

/// <summary>A hardware or software decoder could not decode the stream (as opposed to the stream itself breaking).</summary>
public sealed class DecoderFailedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Tells the UI that the decoder was switched.</summary>
public interface IDecoderNotices
{
    /// <summary>Raised once when Auto mode gave up on Media Foundation; the text says why. Any thread.</summary>
    event Action<string>? FellBackToFFmpeg;
}

/// <summary>A decoder that can be asked whether it works on this machine.</summary>
public interface IProbeableDecoder : IVideoDecoder
{
    bool IsSupported { get; }
}

/// <summary>
/// Chooses the decoder per <see cref="Preferences.Decoder"/>. The Android (scrcpy) stream goes to Media Foundation, to ffmpeg,
/// or in Auto mode to Media Foundation with a switch to ffmpeg if it fails; every other input (iPhone) goes to ffmpeg.
/// </summary>
public sealed class AdaptiveVideoDecoder(IProbeableDecoder mediaFoundation, IVideoDecoder ffmpeg, ILogger<AdaptiveVideoDecoder> log) : IVideoDecoder, IDecoderNotices
{
    private volatile bool _mediaFoundationFailed;

    public event Action<string>? FellBackToFFmpeg;

    /// <summary>Auto mode stopped trying Media Foundation after a failure (until the decoder setting is changed).</summary>
    public bool MediaFoundationFailed => _mediaFoundationFailed;

    public void EnsureAvailable(Preferences preferences)
    {
        if (preferences.Source != Sources.Android) { ffmpeg.EnsureAvailable(preferences); return; }
        switch (preferences.Decoder)
        {
            case DecoderChoice.FFmpeg:
                ffmpeg.EnsureAvailable(preferences);
                break;
            case DecoderChoice.MediaFoundation:
                if (!mediaFoundation.IsSupported)
                    throw new CameraException(CameraError.Other, "Media Foundation cannot decode H.264 on this computer. Choose the ffmpeg decoder in the settings.");
                break;
            default:
                if (!mediaFoundation.IsSupported || _mediaFoundationFailed) ffmpeg.EnsureAvailable(preferences);
                break;
        }
    }

    public async Task DecodeAsync(DecoderInput input, Preferences preferences, FrameSize size, FrameOutput output, CameraError failure, CancellationToken ct)
    {
        if (input.Kind != DecoderInputKind.ScrcpyVideo || input.Stream is null)
        {
            await ffmpeg.DecodeAsync(input, preferences, size, output, failure, ct).ConfigureAwait(false);
            return;
        }
        if (preferences.Decoder == DecoderChoice.MediaFoundation) _mediaFoundationFailed = false; // an explicit choice always tries
        var packets = input.Packets ?? new ScrcpyPacketSource(input.Stream);
        var shared = input with { Packets = packets };

        var useMf = preferences.Decoder switch
        {
            DecoderChoice.FFmpeg => false,
            DecoderChoice.MediaFoundation => true,
            _ => mediaFoundation.IsSupported && !_mediaFoundationFailed,
        };
        if (!useMf)
        {
            await ffmpeg.DecodeAsync(shared, preferences, size, output, failure, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            await mediaFoundation.DecodeAsync(shared, preferences, size, output, failure, ct).ConfigureAwait(false);
        }
        catch (DecoderFailedException e) when (preferences.Decoder == DecoderChoice.Auto && !ct.IsCancellationRequested)
        {
            _mediaFoundationFailed = true;
            log.LogWarning(e, "Media Foundation failed; continuing with ffmpeg");
            FellBackToFFmpeg?.Invoke(e.Message);
            ffmpeg.EnsureAvailable(preferences);
            // The same stream goes on, from the last key frame the source kept.
            await ffmpeg.DecodeAsync(shared with { Replay = true }, preferences, size, output, failure, ct).ConfigureAwait(false);
        }
        catch (DecoderFailedException e) when (!ct.IsCancellationRequested)
        {
            throw new CameraException(failure, $"{CameraException.BaseMessage(failure)}: {e.Message}", e);
        }
    }
}
