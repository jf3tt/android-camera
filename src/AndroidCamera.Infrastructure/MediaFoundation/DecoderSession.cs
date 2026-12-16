using System.Runtime.InteropServices;
using AndroidCamera.Core;
using AndroidCamera.Core.Video;
using Microsoft.Extensions.Logging;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.MediaFoundation;

namespace AndroidCamera.Infrastructure.MediaFoundation;

/// <summary>One H.264 decoder MFT for one picture size, with the machinery that turns its output into BGR24 frames.</summary>
internal sealed unsafe class DecoderSession : IDisposable
{
    private static readonly Guid MfLowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    private static readonly Guid MfSaD3d11Aware = new("206b4fc8-fcf9-4c51-afe3-9764369e33a0");
    private static readonly Guid MfSaD3d11BindFlags = new("eacf97ad-065c-4408-bee3-fdcbfd128be2");
    private static readonly Guid MfMtDefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private const uint NeedMoreInput = 0xC00D6D72, StreamChange = 0xC00D6D61;
    private const int ProvidesSamples = 0x100, CanProvideSamples = 0x200;

    private readonly ILogger _log;
    private readonly FrameSize _out;
    private readonly IMFTransform _mft;

    // GPU path
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IMFDXGIDeviceManager? _manager;
    private ID3D11VideoDevice? _videoDevice;
    private ID3D11VideoContext? _videoContext;
    private ID3D11VideoProcessorEnumerator? _enumerator;
    private ID3D11VideoProcessor? _processor;
    private ID3D11Texture2D? _target, _staging;
    private ID3D11VideoProcessorOutputView? _targetView;
    private readonly Dictionary<(nint, uint), ID3D11VideoProcessorInputView> _inputViews = [];
    private PictureSettings _configured;
    private bool _configuredOnce;

    // CPU path
    private Nv12Converter? _cpu;

    private int _bufferWidth, _bufferHeight, _stride; // the decoder's output surface (aligned), not the visible picture
    private YuvColorSpace _color = YuvColorSpace.Default;

    public int Width { get; }
    public int Height { get; }
    public bool Hardware => _device is not null;
    public string Description { get; private set; } = "software";

    /// <summary>
    /// How the decoded YCbCr becomes RGB: taken from the stream's SPS by the caller, not from the decoder's output type, whose
    /// colour attributes depend on when the decoder renegotiated it. Changing it reconfigures the conversion before the next picture.
    /// </summary>
    public YuvColorSpace ColorSpace
    {
        get => _color;
        set
        {
            if (_color == value) return;
            _color = value;
            _configuredOnce = false;
        }
    }

    private DecoderSession(int width, int height, FrameSize output, ILogger log, IMFTransform mft)
    {
        Width = width;
        Height = height;
        _out = output;
        _log = log;
        _mft = mft;
    }

    public static DecoderSession Create(int width, int height, FrameSize output, ILogger log, YuvColorSpace color = default)
    {
        Exception? hardwareError = null;
        try
        {
            return Create(width, height, output, log, hardware: true, color);
        }
        catch (Exception e) when (e is COMException or SharpGen.Runtime.SharpGenException or InvalidOperationException or NotSupportedException)
        {
            hardwareError = e;
            log.LogWarning(e, "The hardware (D3D11/DXVA) decoder could not be set up; using the software decoder");
        }
        var session = Create(width, height, output, log, hardware: false, color);
        session.Description = "software (" + hardwareError.Message.Trim() + ")";
        return session;
    }

    internal static DecoderSession Create(int width, int height, FrameSize output, ILogger log, bool hardware, YuvColorSpace color = default)
    {
        using var activates = MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoDecoder, 0x1 | 0x40,
            new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.H264 }, null);
        var activate = activates.First();
        var mft = activate.ActivateObject<IMFTransform>();
        var session = new DecoderSession(width, height, output, log, mft) { ColorSpace = color };
        try
        {
            session.Initialize(hardware);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private void Initialize(bool hardware)
    {
        try { _mft.Attributes.Set(MfLowLatency, 1u); } catch (Exception e) { _log.LogDebug(e, "MF_LOW_LATENCY is not supported"); }

        if (hardware)
        {
            var result = D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0], out var device);
            result.CheckError();
            _device = device;
            using (var mt = _device!.QueryInterface<ID3D11Multithread>()) mt.SetMultithreadProtected(true);
            _context = _device.ImmediateContext;
            _manager = MediaFactory.MFCreateDXGIDeviceManager();
            _manager.ResetDevice(_device).CheckError();
            _mft.ProcessMessage(TMessageType.MessageSetD3DManager, (UIntPtr)(nuint)_manager.NativePointer);
            if (_mft.Attributes.GetUInt32(MfSaD3d11Aware) == 0) throw new NotSupportedException("the decoder is not D3D11 aware");
            _mft.Attributes.Set(MfSaD3d11BindFlags, 0x8u); // D3D11_BIND_SHADER_RESOURCE
            _videoDevice = _device.QueryInterface<ID3D11VideoDevice>();
            _videoContext = _context.QueryInterface<ID3D11VideoContext>();
            using var dxgi = _device.QueryInterface<IDXGIDevice>();
            using var adapter = dxgi.GetAdapter();
            Description = "DXVA D3D11 (" + adapter.Description.Description + ")";
        }

        var input = MediaFactory.MFCreateMediaType();
        input.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        input.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);
        MediaFactory.MFSetAttributeSize(input, MediaTypeAttributeKeys.FrameSize, (uint)Width, (uint)Height).CheckError();
        input.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);
        _mft.SetInputType(0, input, 0);
        input.Dispose();

        SelectOutputType();
        _mft.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
        _mft.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
    }

    /// <summary>Picks the decoder's NV12 output and learns its surface size and stride.</summary>
    private void SelectOutputType()
    {
        for (var i = 0; ; i++)
        {
            IMFMediaType type;
            try { type = _mft.GetOutputAvailableType(0, i); }
            catch (SharpGen.Runtime.SharpGenException) { throw new NotSupportedException("the decoder has no NV12 output"); }
            if (type.GetGUID(MediaTypeAttributeKeys.Subtype) != VideoFormatGuids.NV12) { type.Dispose(); continue; }
            _mft.SetOutputType(0, type, 0);
            MediaFactory.MFGetAttributeSize(type, MediaTypeAttributeKeys.FrameSize, out var w, out var h).CheckError();
            _bufferWidth = (int)w;
            _bufferHeight = (int)h;
            _stride = (int)MediaFactory.MFGetAttributeUInt32(type, MfMtDefaultStride, (uint)w);
            if (_stride <= 0) _stride = _bufferWidth;
            type.Dispose();
            foreach (var view in _inputViews.Values) view.Dispose();
            _inputViews.Clear();
            _configuredOnce = false;
            return;
        }
    }

    /// <summary>Feeds one access unit and delivers the pictures it yields (unless <paramref name="skipOutput"/>). Returns whether a frame was delivered.</summary>
    public bool Decode(byte[] data, long ptsMicros, PictureSettings settings, byte[] frame, bool skipOutput, FrameSink deliver)
    {
        if (Hardware && data.Length > 4) H264.NormalizeSps(data, 42); // see NormalizeSps: level 1.0 and plain Baseline make DXVA refuse the stream
        var buffer = MediaFactory.MFCreateMemoryBuffer(data.Length);
        buffer.Lock(out var p, out _, out _);
        Marshal.Copy(data, 0, p, data.Length);
        buffer.Unlock();
        buffer.CurrentLength = data.Length;
        var sample = MediaFactory.MFCreateSample();
        sample.AddBuffer(buffer);
        sample.SampleTime = ptsMicros * 10;
        sample.SampleDuration = 333_333;

        var delivered = false;
        try
        {
            try
            {
                _mft.ProcessInput(0, sample, 0);
            }
            catch (SharpGen.Runtime.SharpGenException e) when ((uint)e.ResultCode.Code == 0xC00D36B5) // MF_E_NOTACCEPTING: take the output first
            {
                delivered |= Drain(settings, frame, skipOutput, deliver);
                _mft.ProcessInput(0, sample, 0);
            }
            delivered |= Drain(settings, frame, skipOutput, deliver);
        }
        finally
        {
            sample.Dispose();
            buffer.Dispose();
        }
        return delivered;
    }

    private bool Drain(PictureSettings settings, byte[] frame, bool skipOutput, FrameSink deliver)
    {
        var delivered = false;
        while (true)
        {
            var info = _mft.GetOutputStreamInfo(0);
            var self = (info.Flags & (ProvidesSamples | CanProvideSamples)) != 0;
            IMFSample? ours = null;
            var buffer = new OutputDataBuffer { StreamID = 0 };
            if (!self)
            {
                ours = MediaFactory.MFCreateSample();
                var mem = MediaFactory.MFCreateMemoryBuffer(Math.Max(info.Size, _stride * _bufferHeight * 3 / 2));
                ours.AddBuffer(mem);
                mem.Dispose();
                buffer.Sample = ours;
            }
            var result = _mft.ProcessOutput(ProcessOutputFlags.None, 1, ref buffer, out _);
            var output = buffer.Sample;
            try
            {
                if ((uint)result.Code == NeedMoreInput) break;
                if ((uint)result.Code == StreamChange)
                {
                    SelectOutputType();
                    continue;
                }
                result.CheckError();
                if (output is null) continue;
                if (!skipOutput)
                {
                    if (Hardware) ProcessGpu(output, settings, frame);
                    else ProcessCpu(output, settings, frame);
                    deliver(frame);
                    delivered = true;
                }
            }
            finally
            {
                if (!ReferenceEquals(output, ours)) output?.Dispose();
                ours?.Dispose();
                buffer.Events?.Dispose();
            }
        }
        return delivered;
    }

    // ---- software ----

    private void ProcessCpu(IMFSample sample, PictureSettings settings, byte[] frame)
    {
        _cpu ??= new Nv12Converter(_out.Width, _out.Height);
        using var buffer = sample.ConvertToContiguousBuffer();
        buffer.Lock(out var p, out _, out var length);
        try
        {
            var span = new ReadOnlySpan<byte>((void*)p, length);
            var ySize = _stride * _bufferHeight;
            var luma = span[..ySize].ToArray();
            var chroma = span[ySize..].ToArray();
            _cpu.Convert(luma, _stride, chroma, _stride, Width, Height, settings, _color, frame);
        }
        finally
        {
            buffer.Unlock();
        }
    }

    // ---- GPU ----

    private void ProcessGpu(IMFSample sample, PictureSettings settings, byte[] frame)
    {
        EnsureProcessor(settings);
        using var buffer = sample.GetBufferByIndex(0);
        using var dxgiBuffer = buffer.QueryInterface<IMFDXGIBuffer>();
        var texturePtr = dxgiBuffer.GetResource(typeof(ID3D11Texture2D).GUID);
        var subresource = dxgiBuffer.SubresourceIndex;
        using var texture = new ID3D11Texture2D(texturePtr);

        if (!_inputViews.TryGetValue((texturePtr, subresource), out var view))
        {
            var desc = new VideoProcessorInputViewDescription
            {
                FourCC = 0,
                ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = subresource },
            };
            view = _videoDevice!.CreateVideoProcessorInputView(texture, _enumerator!, desc);
            _inputViews[(texturePtr, subresource)] = view;
        }

        var stream = new VideoProcessorStream { Enable = true, InputSurface = view };
        _videoContext!.VideoProcessorBlt(_processor!, _targetView!, 0, [stream]).CheckError();
        _context!.CopyResource(_staging!, _target!);
        _context.Map(_staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mapped).CheckError();
        try
        {
            CopyBgraToBgr24((byte*)mapped.DataPointer, (int)mapped.RowPitch, frame, settings.Mirror);
        }
        finally
        {
            _context.Unmap(_staging!, 0);
        }
    }

    private void CopyBgraToBgr24(byte* source, int rowPitch, byte[] frame, bool mirror)
    {
        int w = _out.Width, h = _out.Height;
        fixed (byte* dst0 = frame)
        {
            var dst = dst0;
            Parallel.For(0, h, y =>
            {
                var s = source + (long)y * rowPitch;
                var d = dst + (long)y * w * 3;
                if (!mirror)
                {
                    for (var x = 0; x < w; x++, s += 4, d += 3) { d[0] = s[0]; d[1] = s[1]; d[2] = s[2]; }
                }
                else
                {
                    s += (long)(w - 1) * 4;
                    for (var x = 0; x < w; x++, s -= 4, d += 3) { d[0] = s[0]; d[1] = s[1]; d[2] = s[2]; }
                }
            });
        }
    }

    /// <summary>(Re)creates the video processor and its textures when the surface size or the picture settings changed.</summary>
    private void EnsureProcessor(PictureSettings settings)
    {
        if (_processor is not null && _configuredOnce && _configured.Equals(settings)) return;
        if (_processor is null || !_configuredOnce)
        {
            foreach (var view in _inputViews.Values) view.Dispose();
            _inputViews.Clear();
            _processor?.Dispose();
            _enumerator?.Dispose();
            _targetView?.Dispose();
            _target?.Dispose();
            _staging?.Dispose();
            var content = new VideoProcessorContentDescription
            {
                InputFrameFormat = VideoFrameFormat.Progressive,
                InputWidth = (uint)_bufferWidth,
                InputHeight = (uint)_bufferHeight,
                OutputWidth = (uint)_out.Width,
                OutputHeight = (uint)_out.Height,
                Usage = VideoUsage.PlaybackNormal,
                InputFrameRate = new Rational(30, 1),
                OutputFrameRate = new Rational(30, 1),
            };
            _enumerator = _videoDevice!.CreateVideoProcessorEnumerator(content);
            _processor = _videoDevice.CreateVideoProcessor(_enumerator, 0);
            var desc = new Texture2DDescription
            {
                Width = (uint)_out.Width,
                Height = (uint)_out.Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget,
            };
            _target = _device!.CreateTexture2D(desc);
            desc.Usage = ResourceUsage.Staging;
            desc.BindFlags = BindFlags.None;
            desc.CPUAccessFlags = CpuAccessFlags.Read;
            _staging = _device.CreateTexture2D(desc);
            _targetView = _videoDevice.CreateVideoProcessorOutputView(_target, _enumerator,
                new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D });
        }

        var vc = _videoContext!;
        var vp = _processor!;
        var crop = settings.CropRect(Width, Height);
        var dest = PictureSettings.Letterbox(crop.Width, crop.Height, _out.Width, _out.Height);
        vc.VideoProcessorSetStreamFrameFormat(vp, 0, VideoFrameFormat.Progressive);
        vc.VideoProcessorSetStreamAutoProcessingMode(vp, 0, false);
        vc.VideoProcessorSetStreamSourceRect(vp, 0, true, new RawRect(crop.X, crop.Y, crop.X + crop.Width, crop.Y + crop.Height));
        vc.VideoProcessorSetStreamDestRect(vp, 0, true, new RawRect(dest.X, dest.Y, dest.X + dest.Width, dest.Y + dest.Height));
        vc.VideoProcessorSetOutputTargetRect(vp, true, new RawRect(0, 0, _out.Width, _out.Height));
        vc.VideoProcessorSetOutputBackgroundColor(vp, false, new VideoColor());
        // The stream's colour space in (BT.601 limited range when it says nothing, like ffmpeg), full range RGB out.
        // Nominal_Range: 1 is 16-235, 2 is 0-255.
        var input = new VideoProcessorColorSpace { Usage = 0, RGB_Range = 0, YCbCr_Matrix = _color.Bt709 ? 1u : 0u, YCbCr_xvYCC = 0, Nominal_Range = _color.FullRange ? 2u : 1u };
        var outputCs = new VideoProcessorColorSpace { Usage = 0, RGB_Range = 0, YCbCr_Matrix = 0, YCbCr_xvYCC = 0, Nominal_Range = 2 };
        vc.VideoProcessorSetStreamColorSpace(vp, 0, input);
        vc.VideoProcessorSetOutputColorSpace(vp, outputCs);
        ApplyFilter(vc, vp, VideoProcessorFilter.Brightness, settings.Light / 50.0);
        ApplyFilter(vc, vp, VideoProcessorFilter.Contrast, (settings.Contrast - 100) / 50.0);
        ApplyFilter(vc, vp, VideoProcessorFilter.Saturation, (settings.Color - 100) / 100.0);
        _configured = settings;
        _configuredOnce = true;
    }

    /// <summary>Maps -1..1 (full reduction to full increase) onto the processor's own range for the filter, if it has one.</summary>
    private void ApplyFilter(ID3D11VideoContext vc, ID3D11VideoProcessor vp, VideoProcessorFilter filter, double amount)
    {
        if (Math.Abs(amount) < 1e-6)
        {
            vc.VideoProcessorSetStreamFilter(vp, 0, filter, false, 0);
            return;
        }
        try
        {
            var range = _enumerator!.GetVideoProcessorFilterRange(filter);
            var level = amount > 0
                ? range.Default + (int)Math.Round(amount * (range.Maximum - range.Default))
                : range.Default + (int)Math.Round(amount * (range.Default - range.Minimum));
            vc.VideoProcessorSetStreamFilter(vp, 0, filter, true, Math.Clamp(level, range.Minimum, range.Maximum));
        }
        catch (Exception e)
        {
            _log.LogDebug(e, "The video processor does not support the {Filter} filter", filter);
        }
    }

    public void Dispose()
    {
        try { _mft.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero); } catch { /* shutting down */ }
        try { _mft.ProcessMessage(TMessageType.MessageCommandFlush, UIntPtr.Zero); } catch { /* shutting down */ }
        foreach (var v in _inputViews.Values) v.Dispose();
        _inputViews.Clear();
        _targetView?.Dispose();
        _target?.Dispose();
        _staging?.Dispose();
        _processor?.Dispose();
        _enumerator?.Dispose();
        _videoContext?.Dispose();
        _videoDevice?.Dispose();
        _mft.Dispose();
        _manager?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
    }
}

internal delegate void FrameSink(byte[] frame);
