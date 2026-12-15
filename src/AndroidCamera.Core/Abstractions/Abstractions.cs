using AndroidCamera.Core.Video;

namespace AndroidCamera.Core.Abstractions;

/// <summary>The virtual camera applications read from.</summary>
public interface IFrameSink : IDisposable
{
    /// <summary>Sends one BGR24 frame of the size the sink was opened with.</summary>
    void Send(ReadOnlySpan<byte> frame);

    /// <summary>Whether an application currently reads the camera.</summary>
    bool IsConnected { get; }
}

/// <summary>Opens the virtual camera for an output size and phone source.</summary>
public interface IFrameSinkFactory
{
    /// <exception cref="CameraException">The camera is in use by another instance.</exception>
    IFrameSink Open(FrameSize size);
    IFrameSink Open(FrameSize size, string source) => Open(size);
}

/// <summary>Streams frames from a phone into <see cref="FrameOutput"/> until cancelled or the stream fails.</summary>
public interface IFrameSource
{
    Task RunAsync(Preferences preferences, FrameOutput output, CancellationToken cancellationToken);
}

/// <summary>Where compressed video comes from.</summary>
public enum DecoderInputKind
{
    /// <summary>Raw H.264 elementary stream read from <see cref="DecoderInput.Stream"/>.</summary>
    H264Stream,
    /// <summary>The scrcpy video stream: a codec header, then packets (timestamp, flags, size, H.264 Annex B payload).</summary>
    ScrcpyVideo,
    /// <summary>Motion JPEG over HTTP(S) at <see cref="DecoderInput.Address"/>.</summary>
    MjpegUrl,
    /// <summary>RTSP stream at <see cref="DecoderInput.Address"/>.</summary>
    RtspUrl,
}

/// <param name="Replay">Start from the packets the shared reader has kept (the last key frame onward) instead of the next live one.</param>
/// <param name="Packets">An already opened packet reader over <see cref="Stream"/> (scrcpy only); lets two decoders share one stream.</param>
public sealed record DecoderInput(DecoderInputKind Kind, Stream? Stream = null, string? Address = null, ScrcpyPacketSource? Packets = null, bool Replay = false);

/// <summary>
/// Decodes compressed video, applies the picture settings and delivers BGR24 frames.
/// Stage 2 replaces the ffmpeg implementation with Media Foundation hardware decoding.
/// </summary>
public interface IVideoDecoder
{
    /// <summary>Throws <see cref="CameraException"/> (NoFFmpeg) when the decoder cannot run for these settings.</summary>
    void EnsureAvailable(Preferences preferences);

    /// <param name="failure">The error kind reported, with the decoder's last message, when the stream breaks.</param>
    Task DecodeAsync(DecoderInput input, Preferences preferences, FrameSize size, FrameOutput output, CameraError failure, CancellationToken cancellationToken);
}

/// <summary>Stores accepted settings (file, autostart entry).</summary>
public interface IPreferencesPersistence
{
    void Persist(Preferences old, Preferences next);
}

/// <summary>Reads and writes the settings file.</summary>
public interface IPreferencesStore
{
    Preferences Load();
    void Save(Preferences preferences);
}

/// <summary>Encrypts data for the current Windows user (DPAPI).</summary>
public interface ICredentialProtector
{
    byte[] Protect(byte[] plain);
    byte[] Unprotect(byte[] blob);
}

/// <summary>Android Debug Bridge and scrcpy as far as the monitor needs them.</summary>
public interface IAndroidTools
{
    /// <summary>Runs <c>adb -d args</c> and returns its trimmed output; throws on failure.</summary>
    Task<string> RunAdbAsync(CancellationToken cancellationToken, params string[] args);

    /// <summary>Runs <c>scrcpy -d option</c>; <c>Error</c> is set when it failed.</summary>
    Task<ScrcpyListing> ListAsync(string option, CancellationToken cancellationToken);
}

public sealed record ScrcpyListing(string Text, string? Error);
