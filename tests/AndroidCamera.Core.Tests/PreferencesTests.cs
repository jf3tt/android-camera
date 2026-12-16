using AndroidCamera.Core;
using Microsoft.Extensions.Logging.Abstractions;

namespace AndroidCamera.Core.Tests;

public class PreferencesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ac-tests-" + Guid.NewGuid().ToString("N"));

    public PreferencesTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    private static readonly Preferences D = Preferences.Defaults;

    private JsonPreferencesStore Store(string name, bool encrypt = false) =>
        new(Path.Combine(_dir, name), encrypt ? new ReversingProtector() : null, NullLogger<JsonPreferencesStore>.Instance);

    /// <summary>A trivially reversible stand-in for DPAPI, so credentials are visibly not stored as plain text.</summary>
    private sealed class ReversingProtector : AndroidCamera.Core.Abstractions.ICredentialProtector
    {
        public byte[] Protect(byte[] plain) => plain.Select(b => (byte)(b ^ 0x5A)).ToArray();
        public byte[] Unprotect(byte[] blob) => Protect(blob);
    }

    [Fact]
    public void SourceAndQualityAreTakenTogetherAndNothingElse()
    {
        var edited = D with
        {
            Source = Sources.IOSWiFi, Endpoint = "rtsp://10.0.0.2/live", Lens = "front", CameraID = "2", Size = "1920x1080", FPS = "24", Rate = 4,
            Zoom = 200, Decoder = DecoderChoice.FFmpeg, PauseIdle = true,
        };
        var merged = D.WithSourceAndQuality(edited);
        Assert.Equal(edited with { Zoom = D.Zoom, Decoder = D.Decoder, PauseIdle = D.PauseIdle }, merged);
        Assert.Equal(D, merged.WithSourceAndQuality(D));
    }

    [Fact]
    public void OnlyTheResolutionAndTheKindOfDeviceNeedANewVirtualCamera()
    {
        Assert.True((D with { Rate = 4, FPS = "15", Lens = "front", CameraID = "3", Zoom = 150 }).KeepsVirtualCamera(D));
        Assert.False((D with { Size = "1920x1080" }).KeepsVirtualCamera(D));
        Assert.False((D with { Source = Sources.IOSUsb }).KeepsVirtualCamera(D));
    }

    [Fact]
    public void ManualWhiteBalanceAndFocusCarryTheirValueToTheServer()
    {
        var p = D with { WhiteBalance = WhiteBalanceChoice.Manual, WhiteBalanceKelvin = 3200, Focus = FocusChoice.Manual, FocusPosition = 0 };
        Assert.True(p.IsValid());
        Assert.Equal("manual:3200", p.ServerWhiteBalance);
        Assert.Equal("manual:0", p.ServerFocus);
        Assert.Equal("lock", (p with { WhiteBalance = WhiteBalanceChoice.Lock }).ServerWhiteBalance);
        Assert.Equal("continuous", D.ServerFocus);
        Assert.True((D with { WhiteBalance = WhiteBalanceChoice.WarmFluorescent }).IsValid());
    }

    [Fact]
    public void CapabilitiesFromTheServerLine()
    {
        var caps = CameraCapabilities.TryParse(
            "[server] INFO: acam-caps: awb=auto,lock,daylight,cloudy,shade,twilight,fluorescent,warm-fluorescent,incandescent,manual kelvin=2000-10000 af=continuous,lock,manual focus=10.00");
        Assert.NotNull(caps);
        Assert.Equal(10, caps.WhiteBalance.Count);
        Assert.True(caps.Supports(WhiteBalanceChoice.Manual));
        Assert.Equal([FocusChoice.Continuous, FocusChoice.Lock, FocusChoice.Manual], caps.Focus);
        Assert.Equal(10.0, caps.FocusDiopters);
        Assert.True(double.IsPositiveInfinity(caps.FocusMetres(0)));
        Assert.Equal(0.1, caps.FocusMetres(100), 6);
        Assert.Equal(1.0 / 1.6, caps.FocusMetres(40), 6);

        var front = CameraCapabilities.TryParse("[server] INFO: acam-caps: awb=auto,lock,daylight,future-mode kelvin=2000-10000 af= focus=0.00");
        Assert.NotNull(front);
        Assert.Equal([WhiteBalanceChoice.Auto, WhiteBalanceChoice.Lock, WhiteBalanceChoice.Daylight], front.WhiteBalance); // unknown modes are skipped
        Assert.Empty(front.Focus);
        Assert.Null(CameraCapabilities.TryParse("[server] INFO: Using camera '0'"));
    }

    [Fact]
    public void DefaultsAreValid() => Assert.True(D.IsValid());

    [Fact]
    public void ExposureLockDefaultsToAutoAndRoundTrips()
    {
        File.WriteAllText(Path.Combine(_dir, "settings.json"), "{\"Rate\":10}");
        var store = Store("settings.json");
        var legacy = store.Load();
        Assert.False(legacy.ExposureLocked);
        var locked = legacy with { ExposureLocked = true };
        Assert.Equal(locked, legacy.WithCameraControls(locked));
        Assert.Equal(legacy, locked.WithPanel(legacy));
        Assert.True(locked.SameStreamExceptPanel(legacy));
        store.Save(locked);
        Assert.Equal(locked, store.Load());
    }

    [Theory]
    [InlineData("ae=auto,lock", true)]
    [InlineData("ae=auto", false)]
    [InlineData("", false)]
    public void ExposureLockRequiresAdvertisedSupport(string exposure, bool supported)
    {
        var caps = CameraCapabilities.TryParse($"acam-caps: awb=auto af=continuous {exposure}");
        Assert.NotNull(caps);
        Assert.Equal(supported, caps.SupportsExposureLock);
    }

    [Fact]
    public void BackgroundPreferencesMigrateAndRoundTrip()
    {
        File.WriteAllText(Path.Combine(_dir, "settings.json"), "{\"Rate\":10}");
        var store = Store("settings.json");
        var legacy = store.Load();
        Assert.False(legacy.BackgroundBlur);
        Assert.Equal(50, legacy.BlurStrength);
        var changed = legacy with { BackgroundBlur = true, BlurStrength = 75 };
        Assert.Equal(legacy, changed.WithPanel(legacy));
        Assert.True(changed.SameStreamExceptPanel(legacy));
        Assert.False((changed with { BlurStrength = 0 }).IsValid());
        Assert.False((changed with { BlurStrength = 101 }).IsValid());
        store.Save(changed);
        Assert.Equal(changed, store.Load());
    }

    [Fact]
    public void DecoderDefaultsToAutoAndRestartsTheStreamWhenChanged()
    {
        Assert.Equal(DecoderChoice.Auto, D.Decoder);
        Assert.NotEqual(D.StreamPart, (D with { Decoder = DecoderChoice.FFmpeg }).StreamPart);
    }

    [Fact]
    public void WhiteBalanceAndFocusDefaultToAutomaticAndRestartTheStreamWhenChanged()
    {
        Assert.Equal(WhiteBalanceChoice.Auto, D.WhiteBalance);
        Assert.Equal(FocusChoice.Continuous, D.Focus);
        Assert.True((D with { WhiteBalance = WhiteBalanceChoice.Lock, Focus = FocusChoice.Lock }).IsValid());
        Assert.True((D with { WhiteBalance = WhiteBalanceChoice.Incandescent }).IsValid());
        Assert.NotEqual(D.StreamPart, (D with { WhiteBalance = WhiteBalanceChoice.Lock }).StreamPart);
        Assert.NotEqual(D.StreamPart, (D with { Focus = FocusChoice.Lock }).StreamPart);
    }

    public static TheoryData<string, Func<Preferences, Preferences>> Invalid => new()
    {
        { "source", p => p with { Source = "webcam" } },
        { "lens", p => p with { Lens = "side" } },
        { "size", p => p with { Size = "640x480" } },
        { "fps", p => p with { FPS = "60" } },
        { "rate", p => p with { Rate = 1 } },
        { "zoom", p => p with { Zoom = 301 } },
        { "light", p => p with { Light = -51 } },
        { "contrast", p => p with { Contrast = 49 } },
        { "color", p => p with { Color = 201 } },
        { "decoder", p => p with { Decoder = "gpu" } },
        { "white balance", p => p with { WhiteBalance = "sunset" } },
        { "focus", p => p with { Focus = "macro" } },
        { "colour temperature", p => p with { WhiteBalanceKelvin = 1500 } },
        { "focus position", p => p with { FocusPosition = 101 } },
        { "ios no url", p => p with { Source = Sources.IOSWiFi } },
        { "ios file", p => p with { Source = Sources.IOSUsb, Endpoint = "file:///c:/x" } },
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public void ValidRejects(string name, Func<Preferences, Preferences> mutate) => Assert.False(mutate(D).IsValid(), name);

    [Theory]
    [InlineData("http://10.0.0.2:8080/video", "http://10.0.0.2:8080/video")]
    [InlineData("RTSP://phone.local/live", "rtsp://phone.local/live")]
    [InlineData(" 192.168.1.5:8080/mjpeg ", "http://192.168.1.5:8080/mjpeg")]
    [InlineData("https://u:p%40ss@host/stream", "https://u:p%40ss@host/stream")]
    [InlineData("http://[fe80::1]:8080/v", "http://[fe80::1]:8080/v")]
    public void CameraUrlAccepts(string input, string expected)
    {
        Assert.True(StreamUrl.TryParse(input, out var u));
        Assert.Equal(expected, u.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("file:///etc/passwd")]
    [InlineData("concat:a|b")]
    [InlineData("http://")]
    [InlineData("http://host:0/")]
    [InlineData("http://host:99999/")]
    [InlineData("http://host/#x")]
    [InlineData("ftp://host/")]
    public void CameraUrlRejects(string input)
    {
        Assert.False(StreamUrl.TryParse(input, out _));
        Assert.Equal(CameraError.BadUrl, Assert.Throws<CameraException>(() => StreamUrl.Parse(input)).Kind);
    }

    [Theory]
    [InlineData("http://h/", 80)]
    [InlineData("https://h/", 443)]
    [InlineData("rtsp://h/", 554)]
    [InlineData("http://h:8081/", 8081)]
    public void DefaultPort(string input, int expected) => Assert.Equal(expected, StreamUrl.Parse(input).EffectivePort);

    [Fact]
    public void CredentialsSurviveEscaping()
    {
        var u = StreamUrl.Parse("http://us%3Aer:p%40ss%2Fw@h/x");
        Assert.Equal("us:er", u.User);
        Assert.Equal("p@ss/w", u.Password);
        Assert.Equal("http://us%3Aer:p%40ss%2Fw@h/x", u.ToString());
    }

    [Fact]
    public void Filters()
    {
        Assert.Equal("scale=1280:720:force_original_aspect_ratio=decrease:force_divisible_by=2:flags=fast_bilinear,pad=1280:720:(ow-iw)/2:(oh-ih)/2",
            D.BuildFilters(new(1280, 720)));
        var p = D with { Source = Sources.IOSWiFi, Endpoint = "http://h/", FPS = "24", Zoom = 150, Mirror = true, Light = 10, Contrast = 120, Color = 80 };
        var got = p.BuildFilters(new(1920, 1080));
        foreach (var part in new[] { "fps=24", "crop=trunc(iw*100/150/2)*2:trunc(ih*100/150/2)*2", "hflip", "eq=brightness=0.10:contrast=1.20:saturation=0.80", "pad=1920:1080" })
            Assert.Contains(part, got);
        Assert.StartsWith("fps=24,crop=", got); // fps first, crop before scaling
    }

    [Fact]
    public void RoundTripWithoutPlainCredentials()
    {
        var store = Store("sub/settings.json", encrypt: true);
        var p = D with { Source = Sources.IOSWiFi, Endpoint = "http://user:secret@10.0.0.2:8080/video", Zoom = 140 };
        store.Save(p);
        var raw = File.ReadAllText(Path.Combine(_dir, "sub/settings.json"));
        Assert.DoesNotContain("secret", raw);
        Assert.DoesNotContain("user", raw);
        Assert.Equal(p, store.Load());
    }

    [Fact]
    public void WithoutProtectorCredentialsAreDroppedNotStored()
    {
        var store = Store("settings.json");
        var p = D with { Source = Sources.IOSWiFi, Endpoint = "http://user:secret@10.0.0.2:8080/video", Zoom = 140 };
        store.Save(p);
        Assert.DoesNotContain("secret", File.ReadAllText(Path.Combine(_dir, "settings.json")));
        Assert.Equal(p with { Endpoint = "http://10.0.0.2:8080/video" }, store.Load());
    }

    [Fact]
    public void LoadFallsBack()
    {
        Assert.Equal(D, Store("missing.json").Load());
        File.WriteAllText(Path.Combine(_dir, "bad.json"), """{"Zoom": 900}""");
        Assert.Equal(D, Store("bad.json").Load()); // invalid values give defaults
        File.WriteAllText(Path.Combine(_dir, "broken.json"), "{not json");
        Assert.Equal(D, Store("broken.json").Load());
        File.WriteAllText(Path.Combine(_dir, "partial.json"), """{"Mirror": true}""");
        var got = Store("partial.json").Load();
        Assert.True(got.Mirror); // partial file merges over defaults
        Assert.Equal(D.Size, got.Size);
    }

    [Fact]
    public void CameraIdAndStreamPart()
    {
        foreach (var id in new[] { "", "0", "12" }) Assert.True((D with { CameraID = id }).IsValid(), id);
        foreach (var id in new[] { "a", "-1", "1234", "0;rm" }) Assert.False((D with { CameraID = id }).IsValid(), id);
        var b = D with { Reconnect = !D.Reconnect, CloseToTray = !D.CloseToTray, Autostart = !D.Autostart };
        Assert.Equal(D.StreamPart, b.StreamPart); // app-only settings must not change the stream part
        Assert.NotEqual(D.StreamPart, (b with { PauseIdle = true }).StreamPart);
    }

    [Fact]
    public void OldSettingsKeepNewDefaults()
    {
        File.WriteAllText(Path.Combine(_dir, "settings.json"),
            """{"Source":"android","Lens":"front","Size":"1280x720","FPS":"30","Rate":8,"Zoom":100,"Light":0,"Contrast":100,"Color":100,"Mirror":false}""");
        var got = Store("settings.json").Load();
        Assert.True(got.Reconnect);
        Assert.True(got.CloseToTray);
        Assert.False(got.PauseIdle);
        Assert.Equal("front", got.Lens);
    }

    [Fact]
    public void FileWrittenByTheGoVersionIsReadable()
    {
        // Field names and shapes are the contract with the previous version's settings.json.
        File.WriteAllText(Path.Combine(_dir, "go.json"), """
            {"Source":"ios-usb","Endpoint":"rtsp://172.20.10.1:554/stream","Lens":"back","Size":"1920x1080","FPS":"24","CameraID":"1",
             "Rate":12,"Zoom":120,"Light":5,"Contrast":110,"Color":90,"Mirror":true,"Reconnect":false,"PauseIdle":true,"CloseToTray":false,"Autostart":false}
            """);
        var got = Store("go.json").Load();
        Assert.Equal(new Preferences
        {
            Source = Sources.IOSUsb, Endpoint = "rtsp://172.20.10.1:554/stream", Size = "1920x1080", FPS = "24", CameraID = "1",
            Rate = 12, Zoom = 120, Light = 5, Contrast = 110, Color = 90, Mirror = true, Reconnect = false, PauseIdle = true, CloseToTray = false,
        }, got);
    }
}
