using AndroidCamera.Core;
using AndroidCamera.Core.Abstractions;
using AndroidCamera.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;

namespace AndroidCamera.ViewModels.Tests;

internal sealed class InlineDispatcher : IUiDispatcher
{
    public void Post(Action action) => action();
}

internal sealed class Harness : IAsyncDisposable, IFrameSource, IFrameSinkFactory, IFrameSink, IPreferencesPersistence, IAndroidTools, AndroidCamera.Core.Video.IDecoderNotices
{
    public event Action<string>? FellBackToFFmpeg;
    public void RaiseFallback(string reason) => FellBackToFFmpeg?.Invoke(reason);
    public readonly List<Preferences> Saved = [];
    public PhoneInfoScript Phone = new();
    public readonly CameraSession Session;
    public readonly CameraController Camera;

    public sealed class PhoneInfoScript { public string AdbOutput = ""; public string CameraListing = ""; }

    public Harness(Preferences? prefs = null, Func<AndroidCamera.Core.Video.IPersonSegmenter>? createSegmenter = null)
    {
        Camera = new CameraController(this, this, this, new CameraTiming { ConsumerPoll = TimeSpan.FromMilliseconds(5), PreviewEvery = TimeSpan.FromMilliseconds(1) },
            prefs ?? Preferences.Defaults, NullLogger<CameraController>.Instance, createSegmenter);
        var phone = new PhoneMonitor(this, () => true, NullLogger<PhoneMonitor>.Instance, TimeSpan.FromMilliseconds(20));
        var monitor = new MonitorService(Camera, phone, NullLogger<MonitorService>.Instance);
        Session = new CameraSession(Camera, phone, monitor, new InlineDispatcher(), this);
    }

    public bool DeliverFrames;

    /// <summary>Reported by the source when the camera starts, as the scrcpy server does.</summary>
    public CameraCapabilities? Capabilities;

    public async Task RunAsync(Preferences p, FrameOutput output, CancellationToken ct)
    {
        if (Capabilities is not null) output.ReportCapabilities(Capabilities);
        if (!DeliverFrames)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return;
        }
        var frame = new byte[output.Size.FrameBytes];
        while (!ct.IsCancellationRequested)
        {
            output.Deliver(frame);
            await Task.Delay(5, ct);
        }
    }
    public IFrameSink Open(FrameSize size)
    {
        Interlocked.Increment(ref _opened);
        return this;
    }
    private int _opened;
    /// <summary>How many virtual cameras were created; a restart that keeps the camera does not create one.</summary>
    public int Opened => Volatile.Read(ref _opened);
    public void Send(ReadOnlySpan<byte> frame) { }
    /// <summary>Whether an application reads the virtual camera.</summary>
    public volatile bool Connected;
    public bool IsConnected => Connected;
    public void Dispose() { }
    public void Persist(Preferences old, Preferences next) { lock (Saved) Saved.Add(next); }
    public Task<string> RunAdbAsync(CancellationToken ct, params string[] args) => Task.FromResult(Phone.AdbOutput);
    public Task<ScrcpyListing> ListAsync(string option, CancellationToken ct) => Task.FromResult(new ScrcpyListing(Phone.CameraListing, null));

    public int SavedCount { get { lock (Saved) return Saved.Count; } }
    public async ValueTask DisposeAsync() { await Session.DisposeAsync(); }

    public static async Task Eventually(Func<bool> cond, string what = "condition")
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!cond())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("timed out waiting for " + what);
            await Task.Delay(5);
        }
    }
}

public class SettingsViewModelTests
{
    [Fact]
    public async Task EditsApplyOnceAfterAPause()
    {
        await using var h = new Harness();
        using var vm = new SettingsViewModel(h.Session, TimeSpan.FromMilliseconds(30));
        vm.PauseIdle = true;
        vm.Reconnect = false;
        vm.DecoderIndex = 2; // keeps editing: only the last state is applied
        Assert.Equal(0, h.SavedCount);
        await Harness.Eventually(() => h.SavedCount == 1, "one save");
        await Task.Delay(80);
        Assert.Equal(1, h.SavedCount);
        Assert.True(h.Camera.Current.PauseIdle);
        Assert.False(h.Camera.Current.Reconnect);
        Assert.Equal(DecoderChoice.FFmpeg, h.Camera.Current.Decoder);
    }

    [Fact]
    public async Task ChangesMadeElsewhereAreShownUnlessEditing()
    {
        await using var h = new Harness();
        using var vm = new SettingsViewModel(h.Session, TimeSpan.FromMilliseconds(30));
        h.Session.Begin();
        await h.Camera.ApplyAsync(h.Camera.Current with { Autostart = true }); // the tray menu toggles Start with Windows
        await Harness.Eventually(() => vm.Autostart, "autostart shown");

        vm.PauseIdle = true; // pending edit
        await h.Camera.ApplyAsync(h.Camera.Current with { Light = 10, Rate = 4 }); // the controls panel changes brightness and bitrate meanwhile
        await Harness.Eventually(() => h.SavedCount >= 3, "pending edit applied");
        Assert.True(vm.PauseIdle);
        Assert.True(h.Camera.Current.PauseIdle);
        Assert.Equal(10, h.Camera.Current.Light); // the edit did not undo the changes made on the panel
        Assert.Equal(4, h.Camera.Current.Rate);
    }

    [Fact]
    public async Task ResetRestoresDefaultsButKeepsTheControlsPanel()
    {
        var panel = Preferences.Defaults with { Zoom = 250, Mirror = true, Rate = 12, Size = "1920x1080", FPS = "24", Lens = "front" };
        await using var h = new Harness(panel with { PauseIdle = true, Decoder = DecoderChoice.FFmpeg, CloseToTray = false });
        using var vm = new SettingsViewModel(h.Session, TimeSpan.FromMilliseconds(10));
        Assert.True(vm.PauseIdle);
        await vm.ResetCommand.ExecuteAsync(null);
        Assert.Equal(panel, h.Camera.Current);
        Assert.False(vm.PauseIdle);
        Assert.Equal(0, vm.DecoderIndex);
    }

    [Fact]
    public async Task TheDecoderFollowsTheSourceChosenOnThePanel()
    {
        await using var h = new Harness();
        using var vm = new SettingsViewModel(h.Session, TimeSpan.FromMilliseconds(10));
        using var stream = new StreamViewModel(h.Session, TimeSpan.FromMilliseconds(10));
        h.Session.Begin();
        Assert.True(vm.IsAndroid);
        stream.SourceIndex = 2;
        stream.Endpoint = "192.168.1.5:8080/video";
        await Harness.Eventually(() => !vm.IsAndroid, "decoder hidden for the iPhone");
    }
}

public class StreamViewModelTests
{
    private static string PhoneOutput(string android) =>
        $"Pixel\r\nGoogle\r\nPixel 4\r\n{android}\r\n  status: 3\r\n  level: 80\r\n  scale: 100\r\n  temperature: 301\r\n";

    [Fact]
    public async Task EditsApplyOnceAfterAPause()
    {
        await using var h = new Harness();
        using var vm = new StreamViewModel(h.Session, TimeSpan.FromMilliseconds(30));
        vm.FpsIndex = 1;
        vm.Rate = 10;
        vm.Rate = 12; // keeps dragging: only the last state is applied
        Assert.Equal(0, h.SavedCount);
        await Harness.Eventually(() => h.SavedCount == 1, "one save");
        await Task.Delay(80);
        Assert.Equal(1, h.SavedCount);
        Assert.Equal("24", h.Camera.Current.FPS);
        Assert.Equal(12, h.Camera.Current.Rate);
        Assert.Equal("12 Mbps", vm.RateText);
        Assert.Equal("720p · 24 fps · 12 Mbps", vm.QualitySummary);
    }

    [Fact]
    public async Task UnfinishedAddressIsNotAppliedAndExplainsItself()
    {
        await using var h = new Harness();
        using var vm = new StreamViewModel(h.Session, TimeSpan.FromMilliseconds(10));
        vm.SourceIndex = 2; // iPhone · Wi-Fi
        Assert.True(vm.IsIPhone);
        Assert.Equal(Messages.BadUrl, vm.EndpointError);
        Assert.Equal("iPhone · Wi-Fi", vm.SourceSummary);
        Assert.Equal("720p · 30 fps", vm.QualitySummary); // no bitrate for the iPhone
        await Task.Delay(100);
        Assert.Equal(0, h.SavedCount); // the endpoint is empty, so nothing valid to apply
        Assert.False(vm.HasError); // the address field explains itself

        vm.Endpoint = "192.168.1.5:8080/video";
        Assert.Equal("", vm.EndpointError);
        await Harness.Eventually(() => h.SavedCount == 1, "save after a valid address");
        Assert.Equal(Sources.IOSWiFi, h.Camera.Current.Source);
        Assert.Equal("192.168.1.5:8080/video", h.Camera.Current.Endpoint);
    }

    [Fact]
    public async Task CameraListDrivesOptionsAndWarnings()
    {
        await using var h = new Harness(Preferences.Defaults with { Size = "1920x1080", CameraID = "1", Lens = "front" });
        h.Phone.CameraListing = """
            --camera-id=0    (back, 4000x3000, fps={15, 24, 30}, zoom-range=[1, 8])
                - 1280x720
            --camera-id=1    (front, 3264x2448, fps={10, 15}, zoom-range=[1, 8])
                - 1280x720
            """;
        using var vm = new StreamViewModel(h.Session);
        Assert.Equal(["back", "front", "id:1"], vm.Cameras.Select(c => c.Key)); // the chosen camera is listed even before the phone answers
        h.Session.Begin();
        await Harness.Eventually(() => vm.Cameras.Count == 4, "camera list");
        Assert.Equal("id:1", vm.SelectedCamera!.Key);
        Assert.Contains("camera 1", vm.SelectedCamera.Label);
        Assert.True(vm.CameraHelpWarning);
        Assert.Contains("1920×1080 is not offered", vm.CameraHelp);
        Assert.Contains("30 fps is not offered", vm.CameraHelp);
        Assert.Contains("Frame rates: 10, 15 fps", vm.CameraHelp);
        Assert.Equal("Android · camera 1", vm.SourceSummary);
    }

    [Fact]
    public async Task ChoosingACameraSetsIdAndFacing()
    {
        await using var h = new Harness();
        h.Phone.CameraListing = "    --camera-id=1    (front, 3264x2448, fps={15, 30}, zoom-range=[1, 8])\n        - 1280x720\n";
        using var vm = new StreamViewModel(h.Session, TimeSpan.FromMilliseconds(10));
        h.Session.Begin();
        await Harness.Eventually(() => vm.Cameras.Any(c => c.Key == "id:1"), "camera list");
        vm.SelectedCamera = vm.Cameras.First(c => c.Key == "id:1");
        await Harness.Eventually(() => h.SavedCount == 1, "save");
        Assert.Equal("1", h.Camera.Current.CameraID);
        Assert.Equal("front", h.Camera.Current.Lens);
        vm.SelectedCamera = vm.Cameras.First(c => c.Key == "back");
        await Harness.Eventually(() => h.SavedCount == 2, "save");
        Assert.Equal("", h.Camera.Current.CameraID);
        Assert.Equal("back", h.Camera.Current.Lens);
        Assert.Equal("Android · back camera", vm.SourceSummary);
    }

    [Fact]
    public async Task OnlySourceAndQualityAreWritten()
    {
        await using var h = new Harness();
        using var stream = new StreamViewModel(h.Session, TimeSpan.FromMilliseconds(5));
        using var settings = new SettingsViewModel(h.Session, TimeSpan.FromMilliseconds(5));
        using var picture = new PictureViewModel(h.Session, TimeSpan.FromMilliseconds(5));
        stream.Rate = 12;
        settings.PauseIdle = true;
        picture.Contrast = 130; // all three pending at once
        await Harness.Eventually(() => h.Camera.Current is { Rate: 12, PauseIdle: true, Contrast: 130 }, "all applied");
        await Task.Delay(40);
        Assert.Equal(Preferences.Defaults with { Rate = 12, PauseIdle = true, Contrast = 130 }, h.Camera.Current);
        Assert.Equal(12, stream.Rate);
        Assert.True(settings.PauseIdle);
        Assert.Equal(130, picture.Contrast);
    }

    /// <summary>
    /// A new resolution or device needs a new virtual camera, which Meet or Zoom would see as a camera that stops (the earlier
    /// "picture freezes in Meet" bug). While an application uses the camera these are locked; the rest restarts the stream and
    /// keeps the virtual camera.
    /// </summary>
    [Fact]
    public async Task WhileAnAppUsesTheCameraOnlyChangesThatKeepItApply()
    {
        await using var h = new Harness();
        h.Connected = true;
        using var vm = new StreamViewModel(h.Session, TimeSpan.FromMilliseconds(5));
        h.Session.Begin();
        await Harness.Eventually(() => vm.IsCameraInUse, "camera in use");
        Assert.False(vm.CanChangeFormat);
        Assert.Equal(1, h.Opened);

        vm.SizeIndex = 1; // the control is disabled; a change that slipped through is not applied
        await Harness.Eventually(() => vm.HasError, "explained");
        Assert.Equal(vm.FormatLockedText, vm.Error);
        Assert.Equal("1280x720", h.Camera.Current.Size);
        vm.SizeIndex = 0;

        vm.Rate = 4;
        vm.FpsIndex = 0;
        await Harness.Eventually(() => h.Camera.Current is { Rate: 4, FPS: "15" }, "bitrate and frame rate applied");
        Assert.False(vm.HasError);
        await Task.Delay(100); // the restart has run
        Assert.Equal(1, h.Opened); // the same virtual camera

        h.Connected = false;
        await Harness.Eventually(() => vm.CanChangeFormat, "unlocked");
        vm.SizeIndex = 1;
        await Harness.Eventually(() => h.Camera.Current.Size == "1920x1080", "resolution applied");
        await Harness.Eventually(() => h.Opened == 2, "a new virtual camera for the new size");
    }

    [Theory]
    [InlineData("11", 11)]
    [InlineData("8.1.0", 8)]
    [InlineData("14", 14)]
    [InlineData("", null)]
    [InlineData("unknown", null)]
    public void AndroidMajorReadsTheRelease(string release, int? major) => Assert.Equal(major, StreamViewModel.AndroidMajor(release));

    [Fact]
    public async Task APhoneBeforeAndroid12IsExplained()
    {
        await using var h = new Harness();
        h.Phone.AdbOutput = PhoneOutput("11");
        using var vm = new StreamViewModel(h.Session, TimeSpan.FromMilliseconds(5));
        h.Session.Begin();
        await Harness.Eventually(() => vm.IsPhoneUnsupported, "warning");
        Assert.Contains("Android 11", vm.PhoneUnsupportedText);
        Assert.Contains("Camera mirroring is not supported before Android 12", vm.PhoneUnsupportedText);
        vm.SourceIndex = 1; // an iPhone does not need it
        Assert.False(vm.IsPhoneUnsupported);
    }

    [Fact]
    public async Task APhoneWithAndroid12IsFine()
    {
        await using var h = new Harness();
        h.Phone.AdbOutput = PhoneOutput("12");
        using var vm = new StreamViewModel(h.Session, TimeSpan.FromMilliseconds(5));
        h.Session.Begin();
        await Harness.Eventually(() => h.Session.Phone is not null, "phone read");
        await Task.Delay(300);
        Assert.False(vm.IsPhoneUnsupported);
    }

    [Fact]
    public async Task ARestartIsShownUntilTheStreamIsBack()
    {
        var now = DateTimeOffset.UnixEpoch;
        await using var h = new Harness();
        using var vm = new StreamViewModel(h.Session, TimeSpan.FromMilliseconds(5), () => now);
        Assert.False(vm.IsRestarting);
        vm.Rate = 5; // not streaming: nothing restarts
        await Harness.Eventually(() => h.Camera.Current.Rate == 5, "applied");
        Assert.False(vm.IsRestarting);

        h.Session.Begin();
        await Harness.Eventually(() => h.Session.IsLive, "live");
        vm.Rate = 6;
        await Harness.Eventually(() => vm.IsRestarting, "restart shown");
        now += StreamViewModel.RestartNoticeLimit + TimeSpan.FromSeconds(1); // this fake source never delivers a frame
        await Harness.Eventually(() => !vm.IsRestarting, "notice cleared");
    }
}

public class PictureViewModelTests
{
    [Fact]
    public async Task EditsApplyRightAwayAndAreSaved()
    {
        await using var h = new Harness();
        using var vm = new PictureViewModel(h.Session, TimeSpan.FromMilliseconds(5));
        Assert.False(vm.IsAdjusted);
        Assert.False(vm.ResetCommand.CanExecute(null));
        vm.Zoom = 120;
        vm.Zoom = 150; // dragging: only the last value is applied
        vm.Mirror = true;
        Assert.True(vm.IsAdjusted);
        Assert.True(vm.ResetCommand.CanExecute(null));
        await Harness.Eventually(() => h.Camera.Current.Zoom == 150 && h.Camera.Current.Mirror, "applied");
        await Task.Delay(40);
        Assert.Equal(1, h.SavedCount);
        Assert.Equal("1.50×", vm.ZoomText);
    }

    [Fact]
    public async Task ValuesAreFormattedAndClamped()
    {
        await using var h = new Harness();
        using var vm = new PictureViewModel(h.Session, TimeSpan.FromMilliseconds(5));
        vm.Light = 12.4;
        vm.Contrast = 500; // beyond the slider: clamped instead of rejected
        vm.Color = -3;
        Assert.Equal("+12", vm.LightText);
        Assert.Equal("150%", vm.ContrastText);
        Assert.Equal("0%", vm.ColorText);
        vm.Light = -7;
        Assert.Equal("-7", vm.LightText);
        await Harness.Eventually(() => h.Camera.Current.Light == -7 && h.Camera.Current.Contrast == 150 && h.Camera.Current.Color == 0, "applied");
    }

    [Fact]
    public async Task OnlyPictureSettingsAreWritten()
    {
        await using var h = new Harness();
        using var picture = new PictureViewModel(h.Session, TimeSpan.FromMilliseconds(5));
        using var stream = new StreamViewModel(h.Session, TimeSpan.FromMilliseconds(5));
        stream.Rate = 12;
        picture.Contrast = 130; // both pending at once
        await Harness.Eventually(() => h.Camera.Current.Rate == 12 && h.Camera.Current.Contrast == 130, "both applied");
        await Task.Delay(40);
        Assert.Equal(12, h.Camera.Current.Rate);
        Assert.Equal(130, h.Camera.Current.Contrast);
        Assert.Equal(130, picture.Contrast);
        Assert.Equal(12, stream.Rate);
    }

    [Fact]
    public async Task ResetReturnsOnlyThePictureToDefaults()
    {
        await using var h = new Harness(Preferences.Defaults with { Zoom = 250, Mirror = true, Light = 20, Contrast = 60, Color = 0, Rate = 12, Autostart = true });
        using var vm = new PictureViewModel(h.Session, TimeSpan.FromMilliseconds(5));
        Assert.Equal(250, vm.Zoom);
        Assert.True(vm.IsAdjusted);
        await vm.ResetCommand.ExecuteAsync(null);
        Assert.Equal(Preferences.Defaults with { Rate = 12, Autostart = true }, h.Camera.Current);
        Assert.Equal(100, vm.Zoom);
        Assert.False(vm.Mirror);
        Assert.Equal("1.00×", vm.ZoomText);
        Assert.False(vm.IsAdjusted);
        Assert.False(vm.ResetCommand.CanExecute(null));
    }

    [Fact]
    public async Task ChangesMadeElsewhereAreShownUnlessEditing()
    {
        await using var h = new Harness();
        using var vm = new PictureViewModel(h.Session, TimeSpan.FromMilliseconds(30));
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        h.Session.Begin();
        await h.Camera.ApplyAsync(h.Camera.Current with { Mirror = true }); // the tray menu toggles Mirror
        await Harness.Eventually(() => vm.Mirror, "mirror shown");

        vm.Zoom = 200; // pending edit
        await h.Camera.ApplyAsync(h.Camera.Current with { Rate = 4 });
        await Harness.Eventually(() => h.Camera.Current.Zoom == 200, "pending edit applied");
        Assert.Equal(200, vm.Zoom);
        Assert.Equal(4, h.Camera.Current.Rate);
    }
}

public class CameraPanelTests
{
    private static readonly CameraCapabilities Redmi = CameraCapabilities.TryParse(
        "acam-caps: awb=auto,lock,daylight,cloudy,shade,twilight,fluorescent,warm-fluorescent,incandescent,manual kelvin=2000-10000 af=continuous,lock,manual focus=10.00 ae=auto,lock")!;

    [Fact]
    public async Task ListsShowWhatTheCameraSupports()
    {
        await using var h = new Harness { Capabilities = Redmi };
        using var vm = new PictureViewModel(h.Session, TimeSpan.FromMilliseconds(5));
        Assert.False(vm.CapabilitiesKnown);
        Assert.DoesNotContain(vm.WhiteBalanceOptions, o => o.Key == WhiteBalanceChoice.Manual); // unknown until the camera reports
        Assert.True(vm.IsAndroid);

        h.Session.Start();
        // The capabilities are known a moment before the lists are rebuilt (on the stream's thread in this harness).
        await Harness.Eventually(() => vm.CapabilitiesKnown && vm.WhiteBalanceOptions.Count == WhiteBalanceChoice.All.Count, "capabilities");
        Assert.Equal(3, vm.FocusOptions.Count);
        Assert.Equal(0, vm.WhiteBalanceIndex); // Automatic
        Assert.True(vm.HasFocus);
    }

    [Fact]
    public async Task ExposureLockAppliesAndResetsOnASupportedCamera()
    {
        await using var h = new Harness { Capabilities = Redmi };
        using var vm = new PictureViewModel(h.Session, TimeSpan.FromMilliseconds(5));
        Assert.Equal(0, vm.ExposureIndex);
        Assert.False(vm.CanLockExposure);

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PictureViewModel.CanLockExposure) && vm.CanLockExposure)
                ready.TrySetResult();
        };
        h.Session.Start();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.ExposureIndex = 1;
        await Harness.Eventually(() => h.Camera.Current.ExposureLocked, "exposure locked");

        await vm.ResetCommand.ExecuteAsync(null);
        Assert.Equal(0, vm.ExposureIndex);
        Assert.False(h.Camera.Current.ExposureLocked);
    }

    [Fact]
    public async Task FixedFocusCameraHasNoFocusChoice()
    {
        await using var h = new Harness { Capabilities = CameraCapabilities.TryParse("acam-caps: awb=auto,lock,daylight af= focus=0.00") };
        using var vm = new PictureViewModel(h.Session, TimeSpan.FromMilliseconds(5));
        h.Session.Start();
        await Harness.Eventually(() => vm.CapabilitiesKnown, "capabilities");
        Assert.False(vm.HasFocus);
        Assert.True(vm.IsFixedFocus);
        Assert.False(vm.CanLockExposure);
        vm.ExposureIndex = 1;
        Assert.Equal(0, vm.ExposureIndex);
        Assert.Equal(["auto", "lock", "daylight"], vm.WhiteBalanceOptions.Select(o => o.Key));
    }

    [Fact]
    public async Task ManualWhiteBalanceAndFocusApplyAndReset()
    {
        await using var h = new Harness { Capabilities = Redmi };
        using var vm = new PictureViewModel(h.Session, TimeSpan.FromMilliseconds(5));
        h.Session.Start();
        await Harness.Eventually(() => vm.CapabilitiesKnown, "capabilities");

        vm.WhiteBalanceIndex = vm.WhiteBalanceOptions.Select(o => o.Key).ToList().IndexOf(WhiteBalanceChoice.Manual);
        Assert.True(vm.IsManualWhiteBalance);
        vm.Kelvin = 3333; // steps of 50 K
        vm.FocusIndex = vm.FocusOptions.Select(o => o.Key).ToList().IndexOf(FocusChoice.Manual);
        vm.FocusPosition = 40;
        await Harness.Eventually(() => h.Camera.Current.FocusPosition == 40, "applied");
        var p = h.Camera.Current;
        Assert.Equal((WhiteBalanceChoice.Manual, 3350, FocusChoice.Manual), (p.WhiteBalance, p.WhiteBalanceKelvin, p.Focus));
        Assert.Equal("3350 K", vm.KelvinText);
        Assert.Equal("≈ 62 cm", vm.FocusText);
        Assert.True(vm.IsAdjusted);

        await vm.ResetCommand.ExecuteAsync(null);
        Assert.Equal(Preferences.Defaults, h.Camera.Current);
        Assert.False(vm.IsManualWhiteBalance);
    }

    [Fact]
    public async Task SettingsPageKeepsThePanelsCameraControls()
    {
        await using var h = new Harness(Preferences.Defaults with { WhiteBalance = WhiteBalanceChoice.Lock, Focus = FocusChoice.Lock, Rate = 12 });
        using var settings = new SettingsViewModel(h.Session, TimeSpan.FromMilliseconds(5));
        await settings.ResetCommand.ExecuteAsync(null);
        Assert.Equal(Preferences.Defaults with { WhiteBalance = WhiteBalanceChoice.Lock, Focus = FocusChoice.Lock, Rate = 12 }, h.Camera.Current);
    }
}

public class DecoderSettingTests
{
    [Fact]
    public async Task DecoderChoiceAppliesAndDefaultsToAuto()
    {
        await using var h = new Harness();
        using var vm = new SettingsViewModel(h.Session, TimeSpan.FromMilliseconds(10));
        Assert.Equal(0, vm.DecoderIndex); // Automatic
        vm.DecoderIndex = 2;
        await Harness.Eventually(() => h.SavedCount == 1, "save");
        Assert.Equal(AndroidCamera.Core.DecoderChoice.FFmpeg, h.Camera.Current.Decoder);
        vm.DecoderIndex = 1;
        await Harness.Eventually(() => h.SavedCount == 2, "save");
        Assert.Equal(AndroidCamera.Core.DecoderChoice.MediaFoundation, h.Camera.Current.Decoder);
        vm.DecoderIndex = -1; // a ComboBox reports -1 while its items change
        Assert.Equal(1, vm.DecoderIndex);
    }

    [Fact]
    public async Task FallbackShowsANonBlockingNotice()
    {
        await using var h = new Harness();
        var vm = new CameraViewModel(h.Session);
        Assert.False(vm.ShowNotice);
        h.RaiseFallback("the GPU driver reset");
        Assert.True(vm.ShowNotice);
        Assert.Equal("Decoder switched", vm.NoticeTitle);
        Assert.Contains("ffmpeg", vm.NoticeText);
        Assert.Contains("the GPU driver reset", vm.NoticeText);
        Assert.False(vm.ShowError); // not an error state
    }

    [Fact]
    public async Task BlurFailureShowsNoticeAndTurnsToggleOff()
    {
        await using var h = new Harness(
            Preferences.Defaults with { BackgroundBlur = true },
            () => throw new InvalidOperationException("model load failed"))
        {
            DeliverFrames = true,
        };
        var vm = new CameraViewModel(h.Session);
        using var picture = new PictureViewModel(h.Session, TimeSpan.FromMilliseconds(5));
        Assert.True(picture.BackgroundBlur);

        h.Session.Begin();
        await Harness.Eventually(() => vm.ShowNotice && !picture.BackgroundBlur, "blur notice and toggle off");
        Assert.Equal("Background blur turned off", vm.NoticeTitle);
        Assert.Contains("model load failed", vm.NoticeText);
        Assert.False(vm.ShowError);
        Assert.False(h.Camera.Current.BackgroundBlur);
    }
}

public class CameraViewModelTests
{
    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(59, "0:59")]
    [InlineData(61, "1:01")]
    [InlineData(3600, "1:00:00")]
    [InlineData(3725, "1:02:05")]
    public void Clock(int seconds, string expected) => Assert.Equal(expected, CameraViewModel.Clock(seconds));

    [Fact]
    public async Task ShowsPhoneAndWarnings()
    {
        await using var h = new Harness();
        h.Phone.AdbOutput = "Pixel\r\nGoogle\r\nPixel 7\r\n14\r\n  status: 3\r\n  level: 10\r\n  scale: 100\r\n  temperature: 431\r\n";
        var vm = new CameraViewModel(h.Session);
        var phoneShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Session.Updated += _ =>
        {
            if (vm.PhoneModel == "Pixel") phoneShown.TrySetResult();
        };
        Assert.Equal("Not connected", vm.PhoneModel);
        h.Session.Begin();
        await phoneShown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Phone · Android 14", vm.PhoneSubtitle);
        Assert.Contains("Battery 10%", vm.PhoneDetails);
        Assert.Contains("43.1 °C", vm.PhoneDetails);
        Assert.Contains("hot", vm.PhoneDetails);
        Assert.True(vm.PhoneWarning);
    }

    [Fact]
    public async Task RunningStateAndSummary()
    {
        var failing = new Harness(Preferences.Defaults with { Reconnect = false });
        await using var h = failing;
        var vm = new CameraViewModel(h.Session);
        Assert.Equal("Stopped", vm.StateLabel);
        Assert.False(vm.ShowError);
        Assert.Equal("Start", vm.ToggleLabel);
        h.Session.Begin();
        await Harness.Eventually(() => vm.IsRunning, "running");
        Assert.Equal("Stop", vm.ToggleLabel);
        Assert.Equal("720p", vm.ModeBadge);
        Assert.Equal("30 fps · 8 Mbps", vm.RateText);
        Assert.True(vm.ShowPhone);
    }
}
