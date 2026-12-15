using System.Security.Cryptography;
using System.Text;
using AndroidCamera.Core.Updates;
using Microsoft.Extensions.Logging.Abstractions;

namespace AndroidCamera.ViewModels.Tests;

public sealed class UpdateViewModelTests : IDisposable
{
    private const string Base = "https://github.com/jf3tt/android-camera/releases/download/v0.5.0/";
    private const string Name = "AndroidCamera-0.5.0-win-x64-setup.exe";
    private readonly string _temp = Directory.CreateTempSubdirectory("acupdate-vm-").FullName;
    private readonly Http _http = new();
    private readonly Store _store = new();
    private readonly Launcher _launcher = new();
    private readonly Clock _time = new();
    private readonly byte[] _setup = RandomNumberGenerator.GetBytes(2048);
    private bool _inUse;
    private bool _visible = true;

    public UpdateViewModelTests()
    {
        var json = $$"""
            {"tag_name":"v0.5.0","draft":false,"prerelease":false,"html_url":"https://github.com/jf3tt/android-camera/releases/tag/v0.5.0",
             "assets":[{"name":"{{Name}}","size":{{_setup.Length}},"browser_download_url":"{{Base + Name}}"},
                       {"name":"{{Name}}.sha256","size":100,"browser_download_url":"{{Base + Name}}.sha256"}]}
            """;
        _http.Routes[UpdateEndpoints.GitHub.LatestReleaseApi.AbsoluteUri] = () => (200, Encoding.UTF8.GetBytes(json));
        _http.Routes[Base + Name] = () => (200, _setup);
        _http.Routes[Base + Name + ".sha256"] = () => (200, Encoding.ASCII.GetBytes(Convert.ToHexString(SHA256.HashData(_setup)) + "  " + Name));
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private UpdateViewModel Create(string current = "0.4.0")
    {
        var checker = new UpdateChecker(_http, UpdateEndpoints.GitHub, SemVersion.Parse(current), "test", _time, NullLogger<UpdateChecker>.Instance);
        var downloader = new UpdateDownloader(_http, UpdateEndpoints.GitHub, "test", NullLogger<UpdateDownloader>.Instance);
        return new UpdateViewModel(checker, downloader, _launcher, _store, UpdateEndpoints.GitHub,
            new UpdateHost(() => _inUse, () => _visible, _temp), _time, NullLogger<UpdateViewModel>.Instance);
    }

    [Fact]
    public async Task Startup_check_offers_the_new_version()
    {
        var vm = Create();
        await vm.TickAsync(default);
        Assert.True(vm.ShowBanner);
        Assert.True(vm.ShowActions);
        Assert.Equal("Version 0.5.0 is available", vm.BannerTitle);
        Assert.Equal("https://github.com/jf3tt/android-camera/releases/tag/v0.5.0", vm.ReleaseNotesUrl!.AbsoluteUri);
        Assert.Empty(_launcher.Runs); // never installs without consent by default
    }

    [Fact]
    public async Task Checks_at_most_once_a_day_and_not_when_turned_off()
    {
        var vm = Create();
        await vm.TickAsync(default);
        await vm.TickAsync(default);
        Assert.Equal(1, _http.ApiCalls);
        _time.Now += TimeSpan.FromHours(25);
        await vm.TickAsync(default);
        Assert.Equal(2, _http.ApiCalls);
        vm.AutoCheck = false;
        Assert.False(_store.Saved!.AutoCheck);
        _time.Now += TimeSpan.FromDays(2);
        await vm.TickAsync(default);
        Assert.Equal(2, _http.ApiCalls);
    }

    [Fact]
    public async Task Skip_hides_that_version_for_good()
    {
        var vm = Create();
        await vm.TickAsync(default);
        vm.SkipCommand.Execute(null);
        Assert.False(vm.ShowBanner);
        Assert.Equal("0.5.0", _store.Saved!.SkippedVersion);

        var next = Create(); // next start, a day later
        _time.Now += TimeSpan.FromDays(1);
        await next.TickAsync(default);
        Assert.False(next.ShowBanner);
        Assert.Contains("skipped", next.StatusText);

        await next.CheckNowCommand.ExecuteAsync(null); // a manual check still shows it
        Assert.True(next.ShowBanner);
    }

    [Fact]
    public async Task Later_hides_it_until_the_next_start()
    {
        var vm = Create();
        await vm.TickAsync(default);
        vm.LaterCommand.Execute(null);
        _time.Now += TimeSpan.FromDays(1);
        await vm.TickAsync(default);
        Assert.False(vm.ShowBanner);
        Assert.Equal("", _store.Saved!.SkippedVersion);
    }

    [Fact]
    public async Task Update_now_downloads_verifies_and_starts_setup_with_restart()
    {
        var vm = Create();
        await vm.TickAsync(default);
        _launcher.Hold = new TaskCompletionSource<int>();
        var run = vm.UpdateNowCommand.ExecuteAsync(null);
        await _launcher.Started.Task;
        var (installer, options) = _launcher.Runs.Single();
        Assert.Equal(_setup, File.ReadAllBytes(installer.Path));
        Assert.False(options.VerySilent);
        Assert.False(options.RestartInTray);
        Assert.Equal(("0.4.0", "0.5.0"), (_store.Saved!.PendingFrom, _store.Saved.PendingTo));
        Assert.True(vm.IsDownloading);

        // Setup ending while the app still runs means it did not install (here: the UAC prompt was declined).
        _launcher.Hold.SetResult(5);
        await run;
        Assert.Equal(BannerKind.Error, vm.BannerKind);
        Assert.Equal("", _store.Saved.PendingTo);
        Assert.False(Directory.Exists(installer.Folder)); // the download is removed
    }

    [Fact]
    public async Task Camera_in_use_asks_before_interrupting_the_video()
    {
        _inUse = true;
        var vm = Create();
        await vm.TickAsync(default);
        await vm.UpdateNowCommand.ExecuteAsync(null);
        Assert.Empty(_launcher.Runs);
        Assert.Equal(BannerKind.Warning, vm.BannerKind);
        Assert.Contains("interrupt", vm.BannerMessage);
        Assert.Equal("Update anyway", vm.UpdateLabel);
        await vm.UpdateNowCommand.ExecuteAsync(null);
        Assert.Single(_launcher.Runs);
    }

    [Fact]
    public async Task Automatic_install_waits_while_the_camera_is_in_use()
    {
        _store.Saved = UpdateSettings.Defaults with { AutoInstall = true };
        _inUse = true;
        _visible = false;
        var vm = Create();
        await vm.TickAsync(default);
        Assert.Empty(_launcher.Runs);
        _inUse = false;
        await vm.TickAsync(default);
        var (_, options) = _launcher.Runs.Single();
        Assert.True(options.VerySilent);
        Assert.True(options.RestartInTray);
        // The (fake) Setup ended without installing: automatic installs turn off instead of prompting again and again.
        Assert.False(vm.AutoInstall);
        Assert.False(_store.Saved.AutoInstall);
    }

    [Fact]
    public async Task Automatic_install_skips_the_skipped_version()
    {
        _store.Saved = UpdateSettings.Defaults with { AutoInstall = true, SkippedVersion = "0.5.0" };
        var vm = Create();
        await vm.TickAsync(default);
        Assert.Empty(_launcher.Runs);
    }

    [Fact]
    public async Task Bad_checksum_never_reaches_setup()
    {
        _http.Routes[Base + Name + ".sha256"] = () => (200, Encoding.ASCII.GetBytes(new string('0', 64)));
        var vm = Create();
        await vm.TickAsync(default);
        await vm.UpdateNowCommand.ExecuteAsync(null);
        Assert.Empty(_launcher.Runs);
        Assert.Equal(BannerKind.Error, vm.BannerKind);
        Assert.Contains("checksum", vm.BannerMessage);
        Assert.Empty(Directory.EnumerateDirectories(_temp));
    }

    [Fact]
    public async Task Offline_check_stays_quiet()
    {
        _http.Offline = true;
        var vm = Create();
        await vm.TickAsync(default);
        Assert.False(vm.ShowBanner);
        Assert.Equal("Not checked yet.", vm.StatusText);
        await vm.CheckNowCommand.ExecuteAsync(null);
        Assert.Contains("internet", vm.StatusText); // a manual check says why
        Assert.False(vm.ShowBanner);
    }

    [Fact]
    public void Next_start_reports_the_installed_version()
    {
        _store.Saved = UpdateSettings.Defaults with { PendingFrom = "0.4.0", PendingTo = "0.5.0" };
        var vm = Create("0.5.0");
        vm.Start(new CancellationToken(true));
        Assert.True(vm.ShowBanner);
        Assert.Equal(BannerKind.Success, vm.BannerKind);
        Assert.Equal("Updated to 0.5.0", vm.BannerTitle);
        Assert.Equal("", _store.Saved.PendingTo);
    }

    [Fact]
    public void Next_start_reports_a_failed_install()
    {
        _store.Saved = UpdateSettings.Defaults with { PendingFrom = "0.4.0", PendingTo = "0.5.0" };
        var vm = Create("0.4.0");
        vm.Start(new CancellationToken(true));
        Assert.Equal(BannerKind.Warning, vm.BannerKind);
        Assert.Equal("", _store.Saved.PendingTo);
    }

    private sealed class Http : IUpdateHttp
    {
        public readonly Dictionary<string, Func<(int, byte[])>> Routes = [];
        public int ApiCalls;
        public bool Offline;

        public Task<UpdateResponse> GetAsync(Uri url, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
        {
            if (Offline) throw new HttpRequestException("offline");
            if (url == UpdateEndpoints.GitHub.LatestReleaseApi) ApiCalls++;
            var (status, body) = Routes.TryGetValue(url.AbsoluteUri, out var r) ? r() : (404, []);
            return Task.FromResult(new UpdateResponse(status, new Dictionary<string, string>(), new MemoryStream(body), body.Length));
        }
    }

    private sealed class Store : IUpdateSettingsStore
    {
        public UpdateSettings? Saved;
        public UpdateSettings Load() => Saved ?? UpdateSettings.Defaults;
        public void Save(UpdateSettings settings) => Saved = settings;
    }

    private sealed class Launcher : IInstallerLauncher
    {
        public readonly List<(VerifiedInstaller, InstallOptions)> Runs = [];
        public TaskCompletionSource<int>? Hold;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<int> RunAsync(VerifiedInstaller installer, InstallOptions options, CancellationToken cancellationToken)
        {
            Runs.Add((installer, options));
            Started.TrySetResult();
            return Hold?.Task ?? Task.FromResult(2);
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
