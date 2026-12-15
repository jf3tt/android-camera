using System.Runtime.InteropServices;
using AndroidCamera.Core;
using AndroidCamera.Core.Abstractions;

namespace AndroidCamera.Infrastructure.Sinks;

/// <summary>Opens sessions with the DirectShow virtual camera filter DLL (softcam).</summary>
public sealed class SoftcamSinkFactory(Func<string> dllPath) : IFrameSinkFactory
{
    public IFrameSink Open(FrameSize size) => SoftcamSink.Open(dllPath(), size);
}

/// <summary>One session with the filter DLL: <c>scCreateCamera</c>, <c>scSendFrame</c>, <c>scIsConnected</c>, <c>scDeleteCamera</c>.</summary>
internal sealed unsafe class SoftcamSink : IFrameSink
{
    private nint _library;
    private nint _handle;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _delete;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, void> _send;
    private readonly delegate* unmanaged[Cdecl]<nint, byte> _isConnected;
    private readonly object _gate = new();

    private SoftcamSink(nint library, nint handle, nint delete, nint send, nint isConnected)
    {
        _library = library;
        _handle = handle;
        _delete = (delegate* unmanaged[Cdecl]<nint, void>)delete;
        _send = (delegate* unmanaged[Cdecl]<nint, byte*, void>)send;
        _isConnected = (delegate* unmanaged[Cdecl]<nint, byte>)isConnected;
    }

    public static SoftcamSink Open(string dll, FrameSize size)
    {
        var library = NativeLibrary.Load(dll);
        try
        {
            var create = (delegate* unmanaged[Cdecl]<int, int, float, nint>)NativeLibrary.GetExport(library, "scCreateCamera");
            var delete = NativeLibrary.GetExport(library, "scDeleteCamera");
            var send = NativeLibrary.GetExport(library, "scSendFrame");
            var isConnected = NativeLibrary.GetExport(library, "scIsConnected");
            var handle = create(size.Width, size.Height, 0f); // 0: the filter's default frame rate
            if (handle == 0) throw CameraException.Of(CameraError.CameraBusy);
            return new SoftcamSink(library, handle, delete, send, isConnected);
        }
        catch
        {
            NativeLibrary.Free(library);
            throw;
        }
    }

    public void Send(ReadOnlySpan<byte> frame)
    {
        lock (_gate)
        {
            if (_handle == 0) return;
            fixed (byte* p = frame) _send(_handle, p);
        }
    }

    public bool IsConnected
    {
        get
        {
            lock (_gate) return _handle != 0 && _isConnected(_handle) != 0; // a C++ bool is returned in AL
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_handle == 0) return;
            _delete(_handle);
            _handle = 0;
            NativeLibrary.Free(_library);
            _library = 0;
        }
    }
}
