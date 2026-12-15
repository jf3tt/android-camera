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

    public Harness(Preferences? prefs = null)
    {
        Camera = new CameraController(this, this, this, new CameraTiming { ConsumerPoll = TimeSpan.FromMilliseconds(5), PreviewEvery = TimeSpan.FromMilliseconds(1) },
            prefs ?? Preferences.Defaults, NullLogger<CameraController>.Instance);
        var phone = new PhoneMonitor(this, () => true, NullLogger<PhoneMonitor>.Instance, TimeSpan.FromMilliseconds(20));
        var monitor = new MonitorService(Camera, phone, NullLogger<MonitorService>.Instance);
        Session = new CameraSession(Camera, phone, monitor, new InlineDispatcher(), this);
    }

    public Task RunAsync(Preferences p, FrameOutput output, CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);
    public IFrameSink Open(FrameSize size) => this;
    public void Send(ReadOnlySpan<byte> frame) { }
    public bool IsConnected => false;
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
        vm.Mirror = true;
        vm.Zoom = 120;
        vm.Zoom = 150; // keeps editing: only the last state is applied
        Assert.Equal(0, h.SavedCount);
        await Harness.Eventually(() => h.SavedCount == 1, "one save");
        await Task.Delay(80);
        Assert.Equal(1, h.SavedCount);
        Assert.True(h.Camera.Current.Mirror);
        Assert.Equal(150, h.Camera.Current.Zoom);
        Assert.Equal("1.50×", vm.ZoomText);
    }

    [Fact]
    public async Task UnfinishedAddressIsNotAppliedAndExplainsItself()
    {
        await using var h = new Harness();
        using var vm = new SettingsViewModel(h.Session, TimeSpan.FromMilliseconds(10));
        vm.SourceIndex = 2; // iPhone · Wi-Fi
        Assert.True(vm.IsIPhone);
        Assert.Equal(Messages.BadUrl, vm.EndpointError);
        await Task.Delay(100);
        Assert.Equal(0, h.SavedCount); // the endpoint is empty, so nothing valid to apply

        vm.Endpoint = "192.168.1.5:8080/video";
        Assert.Equal("", vm.EndpointError);
        await Harness.Eventually(() => h.SavedCount == 1, "save after a valid address");
        Assert.Equal(Sources.IOSWiFi, h.Camera.Current.Source);
        Assert.Equal("192.168.1.5:8080/video", h.Camera.Current.Endpoint);
    }

    [Fact]
    public async Task ChangesMadeElsewhereAreShownUnlessEditing()
    {
        await using var h = new Harness();
        using var vm = new SettingsViewModel(h.Session, TimeSpan.FromMilliseconds(30));
        h.Session.Begin();
        await h.Camera.ApplyAsync(h.Camera.Current with { Mirror = true }); // the tray menu toggles Mirror
        await Harness.Eventually(() => vm.Mirror, "mirror shown");

        vm.Zoom = 200; // pending edit
        await h.Camera.ApplyAsync(h.Camera.Current with { Light = 10 });
        await Harness.Eventually(() => h.SavedCount >= 3, "pending edit applied");
        Assert.Equal(200, vm.Zoom);
    }

    [Fact]
    public async Task ResetRestoresDefaults()
    {
        await using var h = new Harness(Preferences.Defaults with { Zoom = 250, Mirror = true, Rate = 12 });
        using var vm = new SettingsViewModel(h.Session, TimeSpan.FromMilliseconds(10));
        Assert.Equal(250, vm.Zoom);
        await vm.ResetCommand.ExecuteAsync(null);
        Assert.Equal(Preferences.Defaults, h.Camera.Current);
        Assert.Equal(100, vm.Zoom);
        Assert.False(vm.Mirror);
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
        using var vm = new SettingsViewModel(h.Session);
        Assert.Equal(["back", "front", "id:1"], vm.Cameras.Select(c => c.Key)); // the chosen camera is listed even before the phone answers
        h.Session.Begin();
        await Harness.Eventually(() => vm.Cameras.Count == 4, "camera list");
        Assert.Equal("id:1", vm.SelectedCamera!.Key);
        Assert.Contains("camera 1", vm.SelectedCamera.Label);
        Assert.True(vm.CameraHelpWarning);
        Assert.Contains("1920×1080 is not offered", vm.CameraHelp);
        Assert.Contains("30 fps is not offered", vm.CameraHelp);
        Assert.Contains("Frame rates: 10, 15 fps", vm.CameraHelp);
    }

    [Fact]
    public async Task ChoosingACameraSetsIdAndFacing()
    {
        await using var h = new Harness();
        h.Phone.CameraListing = "    --camera-id=1    (front, 3264x2448, fps={15, 30}, zoom-range=[1, 8])\n        - 1280x720\n";
        using var vm = new SettingsViewModel(h.Session, TimeSpan.FromMilliseconds(10));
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
        Assert.Contains("ffmpeg", vm.NoticeText);
        Assert.Contains("the GPU driver reset", vm.NoticeText);
        Assert.False(vm.ShowError); // not an error state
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
        Assert.Equal("Not connected", vm.PhoneModel);
        h.Session.Begin();
        await Harness.Eventually(() => vm.PhoneModel == "Pixel", "phone info");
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
