using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using AndroidCamera.Core;
using AndroidCamera.Core.Abstractions;
using Microsoft.Win32;

namespace AndroidCamera.Infrastructure.Sinks;

public sealed class WindowsCameraSinkFactory(Func<string> legacyFilter) : IFrameSinkFactory
{
    private readonly SoftcamSinkFactory _softcam = new(legacyFilter);

    public IFrameSink Open(FrameSize size) => Open(size, Sources.Android);

    public IFrameSink Open(FrameSize size, string source)
    {
        if (source != Sources.Android || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            return _softcam.Open(size);

        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Classes\CLSID\{CE5284AF-13F1-45AC-B1BD-57883B5CED8A}\InprocServer32");
        if (key?.GetValue("") is not string dll || !File.Exists(dll))
            throw new InvalidOperationException("Run install-virtual-camera.ps1 once as administrator to register the camera source.");
        return VirtualCameraSink.Open(size);
    }
}

internal sealed class VirtualCameraSink : IFrameSink
{
    private readonly FramePublisher _frames;
    private IntPtr _camera;

    private VirtualCameraSink(FramePublisher frames, IntPtr camera) => (_frames, _camera) = (frames, camera);

    internal static VirtualCameraSink Open(FrameSize size)
    {
        var frames = new FramePublisher(size);
        try
        {
            Marshal.ThrowExceptionForHR(CameraOpen(frames.Id, size.Width, size.Height, out var camera));
            return new(frames, camera);
        }
        catch
        {
            frames.Dispose();
            throw;
        }
    }

    public void Send(ReadOnlySpan<byte> frame) => _frames.Send(frame);
    public bool IsConnected => _frames.IsConnected;

    public void Dispose()
    {
        var camera = Interlocked.Exchange(ref _camera, IntPtr.Zero);
        if (camera == IntPtr.Zero) return;
        try { CameraClose(camera); }
        finally { _frames.Dispose(); }
    }

    [DllImport("AndroidCameraSource.dll", ExactSpelling = true)]
    private static extern int CameraOpen(Guid pipeId, int width, int height, out IntPtr camera);

    [DllImport("AndroidCameraSource.dll", ExactSpelling = true)]
    private static extern void CameraClose(IntPtr camera);
}

// Each connected Frame Server stream receives whole snapshots. A slow reader holds only
// its own buffer and never blocks the phone decoder or preview. Pipe handles die with the app.
internal sealed class FramePublisher : IFrameSink
{
    internal Guid Id { get; } = Guid.NewGuid();
    internal string PipeName => $"AndroidCamera-{Id:B}";
    private readonly FrameSize _size;
    private readonly byte[] _nv12;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task[] _servers;
    private int _clients;
    private int _disposed;
    public bool IsConnected => Volatile.Read(ref _clients) > 0;

    internal FramePublisher(FrameSize size)
    {
        if (!FrameSize.TryParse(size.ToString(), out _)) throw new ArgumentOutOfRangeException(nameof(size));
        _size = size;
        int pixels = size.Width * size.Height;
        _nv12 = new byte[pixels * 3 / 2];
        _nv12.AsSpan(0, pixels).Fill(16);
        _nv12.AsSpan(pixels).Fill(128);

        var acl = new PipeSecurity();
        using var identity = WindowsIdentity.GetCurrent();
        acl.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        foreach (var sid in new[] { WellKnownSidType.LocalServiceSid, WellKnownSidType.LocalSystemSid })
            acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(sid, null),
                PipeAccessRights.Read | PipeAccessRights.Synchronize, AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));

        var servers = new List<Task>();
        try
        {
            for (var i = 0; i < 2; i++)
            {
                var pipe = NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.Out, 2,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 65536, acl);
                servers.Add(ServeAsync(pipe, _stop.Token));
            }
            _servers = servers.ToArray();
        }
        catch
        {
            _stop.Cancel();
            Task.WhenAll(servers).GetAwaiter().GetResult();
            _stop.Dispose();
            throw;
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        using (pipe)
        {
            var snapshot = new byte[_nv12.Length];
            try
            {
                while (true)
                {
                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    Interlocked.Increment(ref _clients);
                    try
                    {
                        using var clock = new PeriodicTimer(TimeSpan.FromSeconds(1d / 30));
                        do
                        {
                            lock (_gate) _nv12.CopyTo(snapshot, 0);
                            await pipe.WriteAsync(snapshot, token).ConfigureAwait(false);
                        } while (await clock.WaitForNextTickAsync(token).ConfigureAwait(false));
                    }
                    catch (IOException) { /* client stopped the stream */ }
                    finally
                    {
                        Interlocked.Decrement(ref _clients);
                        pipe.Disconnect();
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    public void Send(ReadOnlySpan<byte> frame)
    {
        if (frame.Length != _size.FrameBytes) throw new ArgumentException("Expected one complete BGR24 frame.", nameof(frame));
        lock (_gate)
        {
            // BT.601 limited range, interleaved UV averaged over each 2x2 block.
            int width = _size.Width, height = _size.Height, chroma = width * height;
            for (int y = 0; y < height; y += 2)
            {
                for (int x = 0; x < width; x += 2)
                {
                    int blue = 0, green = 0, red = 0;
                    for (int row = 0; row < 2; row++)
                    {
                        int offset = (y + row) * width + x;
                        for (int col = 0; col < 2; col++)
                        {
                            int i = 3 * (offset + col);
                            int b = frame[i], g = frame[i + 1], r = frame[i + 2];
                            _nv12[offset + col] = (byte)(16 + ((66*r + 129*g + 25*b + 128) >> 8));
                            blue += b; green += g; red += r;
                        }
                    }
                    _nv12[chroma++] = (byte)(128 + ((112*blue - 74*green - 38*red + 512) >> 10));
                    _nv12[chroma++] = (byte)(128 + ((112*red - 94*green - 18*blue + 512) >> 10));
                }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        try { Task.WhenAll(_servers).GetAwaiter().GetResult(); }
        finally { _stop.Dispose(); }
    }
}
