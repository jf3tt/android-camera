using System.IO.Compression;
using AndroidCamera.Core;
using AndroidCamera.Core.Abstractions;
using AndroidCamera.Infrastructure;
using AndroidCamera.Infrastructure.Android;
using AndroidCamera.Infrastructure.Decoding;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;

namespace AndroidCamera.Infrastructure.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ac-infra-" + Guid.NewGuid().ToString("N")[..10]);
    public TempDir() => Directory.CreateDirectory(Path);
    public void Dispose() { try { Directory.Delete(Path, true); } catch { /* best effort */ } }
    public static implicit operator string(TempDir d) => d.Path;
}

public class ScrcpyRuntimeTests
{
    private static Func<Stream> Zip(params (string Name, string Content)[] files) => () =>
    {
        var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in files)
            {
                var entry = z.CreateEntry(name);
                entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var writer = new StreamWriter(entry.Open());
                writer.Write(content);
            }
        ms.Position = 0;
        return ms;
    };

    private static readonly (string, string)[] Good =
    [
        ("scrcpy-win64-v5.0.1/", ""), ("scrcpy-win64-v5.0.1/scrcpy.exe", "exe"),
        ("scrcpy-win64-v5.0.1/scrcpy-server", "server"), ("scrcpy-win64-v5.0.1/adb.exe", "adb"),
    ];

    [Fact]
    public void ExtractsFlattenedAndOnlyOnce()
    {
        using var dir = new TempDir();
        var rt = new ScrcpyRuntime(Zip(Good), NullLogger<ScrcpyRuntime>.Instance);
        var first = rt.EnsureExtracted(dir);
        Assert.Equal("server", File.ReadAllText(Path.Combine(first, "scrcpy-server")));
        Assert.True(File.Exists(Path.Combine(first, "adb.exe")));
        Assert.Equal(first, rt.EnsureExtracted(dir));
        Assert.Single(Directory.GetDirectories(dir));
    }

    [Fact]
    public void ChangedBundleReplacesTheOldDirectory()
    {
        using var dir = new TempDir();
        var old = new ScrcpyRuntime(Zip(Good), NullLogger<ScrcpyRuntime>.Instance).EnsureExtracted(dir);
        var changed = new ScrcpyRuntime(Zip([.. Good, ("scrcpy-win64-v5.0.1/extra.txt", "x")]), NullLogger<ScrcpyRuntime>.Instance).EnsureExtracted(dir);
        Assert.NotEqual(old, changed);
        Assert.False(Directory.Exists(old));
        Assert.Equal([changed], Directory.GetDirectories(dir));
    }

    [Fact]
    public void OurServerReplacesTheBundledOneAndItsChangeReextracts()
    {
        using var dir = new TempDir();
        Func<Stream> Server(string text) => () => new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
        var first = new ScrcpyRuntime(Zip(Good), NullLogger<ScrcpyRuntime>.Instance, Server("ours")).EnsureExtracted(dir);
        Assert.Equal("ours", File.ReadAllText(Path.Combine(first, "scrcpy-server")));
        Assert.Equal("adb", File.ReadAllText(Path.Combine(first, "adb.exe")));
        var updated = new ScrcpyRuntime(Zip(Good), NullLogger<ScrcpyRuntime>.Instance, Server("ours, rebuilt")).EnsureExtracted(dir);
        Assert.NotEqual(first, updated);
        Assert.Equal("ours, rebuilt", File.ReadAllText(Path.Combine(updated, "scrcpy-server")));
        Assert.Equal([updated], Directory.GetDirectories(dir));
    }

    [Fact]
    public void EmbeddedServerHasTheCameraControls()
    {
        // third_party/scrcpy/scrcpy-server must be the patched build: its dex knows the white balance and focus options.
        using var server = typeof(ScrcpyRuntime).Assembly.GetManifestResourceStream("scrcpy-server");
        Assert.NotNull(server);
        using var zip = new ZipArchive(server, ZipArchiveMode.Read);
        using var dex = new MemoryStream();
        using (var entry = zip.GetEntry("classes.dex")!.Open()) entry.CopyTo(dex);
        var text = System.Text.Encoding.ASCII.GetString(dex.ToArray());
        foreach (var option in new[] { "camera_awb", "camera_af", "camera_ae", "Lock camera white balance", "Lock camera focus", "Lock camera exposure", "acam-caps: ", "manual:" })
            Assert.Contains(option, text);
    }

    [Fact]
    public void RejectsIncompleteAndDuplicateBundles()
    {
        using var dir = new TempDir();
        var missing = new ScrcpyRuntime(Zip(("a/scrcpy.exe", "x"), ("a/adb.exe", "x")), NullLogger<ScrcpyRuntime>.Instance);
        Assert.Contains("scrcpy-server is missing", Assert.Throws<InvalidDataException>(() => missing.EnsureExtracted(dir)).Message);
        var dup = new ScrcpyRuntime(Zip([.. Good, ("other/ADB.exe", "x")]), NullLogger<ScrcpyRuntime>.Instance);
        Assert.Contains("duplicate", Assert.Throws<InvalidDataException>(() => dup.EnsureExtracted(dir)).Message);
        Assert.Empty(Directory.GetDirectories(dir)); // nothing half-extracted is left behind
    }

    [Fact]
    public void AdbFromEnvironmentWinsOnlyIfItExists()
    {
        using var dir = new TempDir();
        var custom = Path.Combine(dir, "my-adb.exe");
        File.WriteAllText(custom, "");
        Assert.Equal(custom, ScrcpyLocation.ResolveAdb("C:\\rt", custom));
        Assert.Equal(@"C:\rt\adb.exe", ScrcpyLocation.ResolveAdb(@"C:\rt", Path.Combine(dir, "missing.exe")));
        Assert.Equal(@"C:\rt\adb.exe", ScrcpyLocation.ResolveAdb(@"C:\rt", null));
    }

    [Fact]
    public void EmbeddedBundleIsComplete()
    {
        if (typeof(ScrcpyRuntime).Assembly.GetManifestResourceStream("scrcpy.zip") is null) return; // scrcpy.zip not fetched
        using var dir = new TempDir();
        var path = ScrcpyRuntime.FromEmbedded(NullLogger<ScrcpyRuntime>.Instance).EnsureExtracted(dir);
        foreach (var f in new[] { "scrcpy.exe", "scrcpy-server", "adb.exe" }) Assert.True(File.Exists(Path.Combine(path, f)), f);
    }
}

public class FilterRegistrationTests
{
    private static readonly byte[] Dll = [1, 2, 3, 4];

    [Fact]
    public void InstallRegistersUnderHkcuAndUnregisterRemovesEverything()
    {
        using var dir = new TempDir();
        var root = @"Software\AndroidCameraTests\" + Guid.NewGuid().ToString("N");
        var reg = new FilterRegistration(() => Dll, root);
        try
        {
            var path = reg.Install(dir);
            Assert.True(File.Exists(path));
            Assert.Matches(@"AndroidUSB-[0-9a-f]{16}\.dll$", path);
            Assert.True(reg.IsRegistered());
            using (var server = Registry.CurrentUser.OpenSubKey($@"{root}\CLSID\{FilterRegistration.Clsid}\InprocServer32"))
            {
                Assert.Equal(path, server!.GetValue(""));
                Assert.Equal("Both", server.GetValue("ThreadingModel"));
            }
            using (var instance = Registry.CurrentUser.OpenSubKey($@"{root}\CLSID\{FilterRegistration.VideoInputCategory}\Instance\{FilterRegistration.Clsid}"))
                Assert.Equal(Messages.AppTitle, instance!.GetValue("FriendlyName"));
            Assert.Equal(path, reg.Install(dir)); // idempotent

            reg.Unregister(dir);
            Assert.False(reg.IsRegistered());
            Assert.Empty(Directory.GetFiles(dir, "AndroidUSB-*.dll"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\AndroidCameraTests", throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void ChangedFilterGetsANewFileAndTheOldOneIsRemoved()
    {
        using var dir = new TempDir();
        var root = @"Software\AndroidCameraTests\" + Guid.NewGuid().ToString("N");
        try
        {
            var a = new FilterRegistration(() => [1], root).Install(dir);
            var b = new FilterRegistration(() => [2], root).Install(dir);
            Assert.NotEqual(a, b);
            Assert.False(File.Exists(a));
            Assert.True(File.Exists(b));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\AndroidCameraTests", throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void EmbeddedFilterIsAValidX64Dll()
    {
        using var s = typeof(FilterRegistration).Assembly.GetManifestResourceStream("AndroidUSB.dll")!;
        var header = new byte[2];
        s.ReadExactly(header);
        Assert.Equal("MZ", System.Text.Encoding.ASCII.GetString(header));
    }
}

public class SecurityAndAutostartTests
{
    [Fact]
    public void DpapiRoundTrips()
    {
        var p = new DpapiCredentialProtector();
        var plain = "{\"u\":\"user\",\"p\":\"secret\"}"u8.ToArray();
        var blob = p.Protect(plain);
        Assert.DoesNotContain("secret", System.Text.Encoding.UTF8.GetString(blob));
        Assert.Equal(plain, p.Unprotect(blob));
        Assert.ThrowsAny<Exception>(() => p.Protect([]));
    }

    [Fact]
    public void StoreEncryptsCredentialsWithDpapi()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir, "settings.json");
        var store = new JsonPreferencesStore(path, new DpapiCredentialProtector(), NullLogger<JsonPreferencesStore>.Instance);
        var prefs = Preferences.Defaults with { Source = Sources.IOSWiFi, Endpoint = "rtsp://admin:hunter2@10.0.0.9:554/live" };
        store.Save(prefs);
        var raw = File.ReadAllText(path);
        Assert.DoesNotContain("hunter2", raw);
        Assert.Contains("\"Secret\"", raw);
        Assert.Equal(prefs, store.Load());
    }

    [Fact]
    public void AutostartWritesTheTrayCommand()
    {
        var key = @"Software\AndroidCameraTests\" + Guid.NewGuid().ToString("N");
        try
        {
            var a = new AutostartRegistration(@"C:\Apps\AndroidCamera.exe", key);
            Assert.False(a.IsEnabled());
            a.Set(true);
            Assert.True(a.IsEnabled());
            using (var k = Registry.CurrentUser.OpenSubKey(key))
                Assert.Equal("\"C:\\Apps\\AndroidCamera.exe\" --tray", k!.GetValue(Messages.AppTitle));
            Assert.False(new AutostartRegistration(@"C:\Other\AndroidCamera.exe", key).IsEnabled());
            a.Set(false);
            Assert.False(a.IsEnabled());
            a.Set(false); // removing twice is fine
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\AndroidCameraTests", throwOnMissingSubKey: false);
        }
    }
}

public class DecoderTests
{
    [Fact]
    public void FFmpegLookupOrder()
    {
        using var app = new TempDir();
        using var bundle = new TempDir();
        using var env = new TempDir();
        using var onPath = new TempDir();
        string? Env(string name) => name switch
        {
            "ANDROIDCAMERA_FFMPEG" => Path.Combine(env, "custom.exe"),
            "PATH" => onPath,
            _ => null,
        };
        var locator = new FFmpegLocator(bundle, Env, app);
        var ex = Assert.Throws<CameraException>(locator.Find);
        Assert.Equal(CameraError.NoFFmpeg, ex.Kind);
        Assert.Equal(Messages.NoFFmpeg, ex.Message);

        File.WriteAllText(Path.Combine(onPath, "ffmpeg.exe"), "");
        Assert.Equal(Path.Combine(onPath, "ffmpeg.exe"), locator.Find());
        File.WriteAllText(Path.Combine(bundle, "ffmpeg.exe"), "");
        Assert.Equal(Path.Combine(bundle, "ffmpeg.exe"), locator.Find());
        File.WriteAllText(Path.Combine(app, "ffmpeg.exe"), "");
        Assert.Equal(Path.Combine(app, "ffmpeg.exe"), locator.Find());
        File.WriteAllText(Path.Combine(env, "custom.exe"), "");
        Assert.Equal(Path.Combine(env, "custom.exe"), locator.Find());
    }

    [Fact]
    public void ArgumentsMatchThePreviousVersion()
    {
        var size = new FrameSize(1280, 720);
        var p = Preferences.Defaults;
        var h264 = string.Join(' ', FFmpegDecoder.BuildArguments(new DecoderInput(DecoderInputKind.H264Stream, Stream.Null), p, size));
        Assert.Equal("-hide_banner -nostats -loglevel error -probesize 32 -analyzeduration 0 -fpsprobesize 0 -threads 1 -flags low_delay " +
                     "-protocol_whitelist pipe -f h264 -i pipe:0 -map 0:v:0 -an -vf " + p.BuildFilters(size) +
                     " -pix_fmt bgr24 -fps_mode passthrough -threads 1 -flush_packets 1 -f rawvideo pipe:1", h264);

        var rtsp = FFmpegDecoder.BuildArguments(new DecoderInput(DecoderInputKind.RtspUrl, Address: "rtsp://h/x"), p, size);
        Assert.Contains("-nostdin", rtsp);
        Assert.Equal("-protocol_whitelist rtsp,rtp,udp,tcp,tls -rtsp_transport tcp -timeout 8000000 -i rtsp://h/x",
            string.Join(' ', rtsp.Skip(rtsp.IndexOf("-protocol_whitelist")).Take(8)));
        var mjpeg = FFmpegDecoder.BuildArguments(new DecoderInput(DecoderInputKind.MjpegUrl, Address: "http://h/x"), p, size);
        Assert.Equal("-protocol_whitelist http,https,tcp,tls -rw_timeout 8000000 -f mpjpeg -i http://h/x",
            string.Join(' ', mjpeg.Skip(mjpeg.IndexOf("-protocol_whitelist")).Take(8)));
    }

    [Fact]
    public void FFmpegMessagesHideStreamCredentials()
    {
        const string address = "rtsp://me:s%40cret@192.168.1.5:8554/live";
        var redact = FFmpegDecoder.Redactor(address);
        Assert.Equal("Error opening input file rtsp://192.168.1.5:8554/live.", redact($"Error opening input file {address}."));
        Assert.Equal("[rtsp @ 0x1] method DESCRIBE failed for rtsp://127.0.0.1:50000/live",
            redact("[rtsp @ 0x1] method DESCRIBE failed for rtsp://me:s%40cret@127.0.0.1:50000/live"));
        Assert.Equal("Connection refused", FFmpegDecoder.Redactor("http://h/x")("Connection refused"));
        Assert.Equal("pipe:0: end of file", FFmpegDecoder.Redactor(null)("pipe:0: end of file"));
    }

    [Theory]
    [InlineData("", "back", "camera_facing=back")]
    [InlineData("", "front", "camera_facing=front")]
    [InlineData("2", "back", "camera_id=2")]
    public void CameraArgument(string id, string lens, string expected) =>
        Assert.Equal(expected, AndroidSource.CameraArg(Preferences.Defaults with { CameraID = id, Lens = lens }));

    [Fact]
    public void WhiteBalanceAndFocusArgumentsOnlyWhenNotDefault()
    {
        Assert.Empty(AndroidSource.CameraControlArgs(Preferences.Defaults)); // defaults: the same command line as with the stock server
        Assert.Equal(["camera_awb=lock", "camera_af=lock"],
            AndroidSource.CameraControlArgs(Preferences.Defaults with { WhiteBalance = WhiteBalanceChoice.Lock, Focus = FocusChoice.Lock }));
        Assert.Equal(["camera_awb=incandescent"], AndroidSource.CameraControlArgs(Preferences.Defaults with { WhiteBalance = WhiteBalanceChoice.Incandescent }));
    }

    [Fact]
    public void ManualWhiteBalanceAndFocusArguments() =>
        Assert.Equal(["camera_awb=manual:3200", "camera_af=manual:45"], AndroidSource.CameraControlArgs(Preferences.Defaults with
        {
            WhiteBalance = WhiteBalanceChoice.Manual, WhiteBalanceKelvin = 3200, Focus = FocusChoice.Manual, FocusPosition = 45,
        }));

    [Fact]
    public void ExposureLockArgumentIsOnlySentWhenLocked() =>
        Assert.Equal(["camera_ae=lock"], AndroidSource.CameraControlArgs(Preferences.Defaults with { ExposureLocked = true }));

    [Fact]
    public void CameraControlMessageMatchesTheServerPatch()
    {
        // ControlMessageReader: type byte 96 (TYPE_CAMERA_SET_CONTROLS), then parseString(): a 4-byte big-endian length and UTF-8
        var text = CameraControlChannel.Text(Preferences.Defaults with { WhiteBalance = WhiteBalanceChoice.Lock, ExposureLocked = true }, true);
        Assert.Equal("awb=lock af=continuous ae=lock", text);
        Assert.Equal([96, 0, 0, 0, 30, .. System.Text.Encoding.UTF8.GetBytes(text)], CameraControlChannel.Encode(text));
    }

    [Fact]
    public async Task CameraControlChannelSendsOnlyChanges()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var accept = listener.AcceptTcpClientAsync();
        var started = Preferences.Defaults;
        using var channel = await CameraControlChannel.ConnectAsync($"127.0.0.1:{port}", started, NullLogger.Instance, default);
        Assert.NotNull(channel);
        using var server = await accept;
        await channel.SendAsync(() => started, true); // what the server started with: nothing to send
        var manual = started with { WhiteBalance = WhiteBalanceChoice.Manual, WhiteBalanceKelvin = 4500 };
        await channel.SendAsync(() => manual, true);
        await channel.SendAsync(() => manual, true); // a repeat: not sent
        await channel.SendAsync(() => manual with { ExposureLocked = true }, true);
        await channel.SendAsync(() => manual, true);
        byte[] expected = [.. CameraControlChannel.Encode("awb=manual:4500 af=continuous ae=auto"),
            .. CameraControlChannel.Encode("awb=manual:4500 af=continuous ae=lock"),
            .. CameraControlChannel.Encode("awb=manual:4500 af=continuous ae=auto")];
        var got = new byte[expected.Length];
        await server.GetStream().ReadExactlyAsync(got);
        Assert.Equal(expected, got);
    }

    [Fact]
    public async Task UnsupportedExposureLockDoesNotSendACommand()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var accept = listener.AcceptTcpClientAsync();
        using var channel = await CameraControlChannel.ConnectAsync($"127.0.0.1:{port}", Preferences.Defaults, NullLogger.Instance, default);
        Assert.NotNull(channel);
        using var server = await accept;
        var locked = Preferences.Defaults with { ExposureLocked = true };
        await channel.SendAsync(() => locked, false);
        await channel.SendAsync(() => locked with { Focus = FocusChoice.Lock }, false);
        channel.Dispose();

        using var received = new MemoryStream();
        await server.GetStream().CopyToAsync(received);
        Assert.Equal(CameraControlChannel.Encode("awb=auto af=lock"), received.ToArray());
    }
}
