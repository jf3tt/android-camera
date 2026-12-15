using System.Security.Cryptography;
using System.Text;
using AndroidCamera.Core.Updates;
using Microsoft.Extensions.Logging.Abstractions;

namespace AndroidCamera.Core.Tests;

/// <summary>An <see cref="IUpdateHttp"/> that answers from a table and records the requests.</summary>
internal sealed class FakeHttp : IUpdateHttp
{
    public readonly Dictionary<string, Func<IReadOnlyDictionary<string, string>, UpdateResponse>> Routes = new(StringComparer.Ordinal);
    public readonly List<(Uri Url, IReadOnlyDictionary<string, string> Headers)> Requests = [];
    public Exception? Throw;

    public Task<UpdateResponse> GetAsync(Uri url, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
    {
        Requests.Add((url, headers));
        if (Throw is not null) throw Throw;
        return Task.FromResult(Routes.TryGetValue(url.AbsoluteUri, out var route)
            ? route(headers)
            : Response(404, ""));
    }

    public static UpdateResponse Response(int status, string body, params (string, string)[] headers) =>
        Response(status, Encoding.UTF8.GetBytes(body), headers);

    public static UpdateResponse Response(int status, byte[] body, params (string, string)[] headers) =>
        new(status, headers.ToDictionary(h => h.Item1, h => h.Item2, StringComparer.OrdinalIgnoreCase), new MemoryStream(body), body.Length);
}

internal sealed class FixedTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

public class SemVersionTests
{
    [Theory]
    [InlineData("0.4.0", "0.4.1", -1)]
    [InlineData("v0.4.0", "0.4.0", 0)]
    [InlineData("1.0.0", "0.99.99", 1)]
    [InlineData("0.10.0", "0.9.0", 1)]
    [InlineData("1.0.0-alpha", "1.0.0", -1)]
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1", -1)]
    [InlineData("1.0.0-alpha.1", "1.0.0-alpha.beta", -1)]
    [InlineData("1.0.0-alpha.beta", "1.0.0-beta", -1)]
    [InlineData("1.0.0-beta.2", "1.0.0-beta.11", -1)]
    [InlineData("1.0.0-beta.11", "1.0.0-rc.1", -1)]
    [InlineData("1.0.0+build.5", "1.0.0", 0)]
    [InlineData("0.4.1-test.1", "0.4.1-test.2", -1)]
    [InlineData("0.4.1-test.2", "0.4.1", -1)]
    public void Compares_by_semver_precedence(string a, string b, int expected)
    {
        Assert.Equal(expected, Math.Sign(SemVersion.Parse(a).CompareTo(SemVersion.Parse(b))));
        Assert.Equal(-expected, Math.Sign(SemVersion.Parse(b).CompareTo(SemVersion.Parse(a))));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("01.2.3")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3-01")]
    [InlineData("1.2.3-a..b")]
    [InlineData("1.2.x")]
    [InlineData("latest")]
    public void Rejects_invalid_versions(string text) => Assert.False(SemVersion.TryParse(text, out _));

    [Fact]
    public void Formats_without_v_and_build_metadata()
    {
        Assert.Equal("1.2.3-rc.1", SemVersion.Parse("v1.2.3-rc.1+abc").ToString());
        Assert.Equal("0.4.0", SemVersion.Parse("0.4.0+5f2a1c").ToString());
    }
}

public class UpdateEndpointTests
{
    private static readonly UpdateEndpoints GitHub = UpdateEndpoints.GitHub;
    private const string Name = "AndroidCamera-0.5.0-win-x64-setup.exe";

    [Fact]
    public void Api_is_github_https() =>
        Assert.Equal("https://api.github.com/repos/jf3tt/android-camera/releases/latest", GitHub.LatestReleaseApi.AbsoluteUri);

    [Theory]
    [InlineData("https://github.com/jf3tt/android-camera/releases/download/v0.5.0/" + Name, true)]
    [InlineData("http://github.com/jf3tt/android-camera/releases/download/v0.5.0/" + Name, false)]          // not HTTPS
    [InlineData("https://github.com:8443/jf3tt/android-camera/releases/download/v0.5.0/" + Name, false)]    // odd port
    [InlineData("https://github.com.evil.com/jf3tt/android-camera/releases/download/v0.5.0/" + Name, false)]
    [InlineData("https://user@github.com/jf3tt/android-camera/releases/download/v0.5.0/" + Name, false)]
    [InlineData("https://github.com/other/android-camera/releases/download/v0.5.0/" + Name, false)]          // another repository
    [InlineData("https://github.com/jf3tt/android-camera/releases/download/v0.4.0/" + Name, false)]          // another tag
    [InlineData("https://github.com/jf3tt/android-camera/releases/download/v0.5.0/other.exe", false)]
    [InlineData("https://github.com/jf3tt/android-camera/releases/download/v0.5.0/" + Name + "?x=1", false)]
    [InlineData("https://github.com/jf3tt/android-camera/releases/download/v0.5.0/../../../x/" + Name, false)]
    [InlineData("https://objects.githubusercontent.com/jf3tt/android-camera/releases/download/v0.5.0/" + Name, false)] // storage only via redirect
    public void Accepts_only_this_repositorys_release_assets(string url, bool ok) =>
        Assert.Equal(ok, GitHub.IsReleaseAsset(new Uri(url), "v0.5.0", Name));

    [Theory]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset/1/2?sig=x", true)]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset-2e65be/1/2", true)]
    [InlineData("https://github.com/jf3tt/android-camera/releases/download/v0.5.0/x", true)]
    [InlineData("http://release-assets.githubusercontent.com/x", false)]
    [InlineData("https://evil.com/x", false)]
    [InlineData("https://githubusercontent.com.evil.com/x", false)]
    [InlineData("http://127.0.0.1:8765/x", false)]
    public void Follows_only_github_redirects(string url, bool ok) => Assert.Equal(ok, GitHub.IsAllowedRedirect(new Uri(url)));

    [Theory]
    [InlineData("http://127.0.0.1:8765", true)]
    [InlineData("http://localhost:8765/", true)]
    [InlineData("http://[::1]:8765", true)]
    [InlineData("https://api.github.com", false)]
    [InlineData("http://192.168.1.10:8765", false)]
    [InlineData("http://example.com", false)]
    [InlineData("file:///C:/x", false)]
    [InlineData("not a url", false)]
    public void Test_server_must_be_loopback(string url, bool ok)
    {
        var endpoints = UpdateEndpoints.FromEnvironment(url, out var rejected);
        Assert.Equal(ok, endpoints.IsTestServer);
        Assert.Equal(!ok, rejected);
        if (!ok) Assert.Same(UpdateEndpoints.GitHub, endpoints);
    }

    [Fact]
    public void Test_server_keeps_downloads_on_itself()
    {
        var test = UpdateEndpoints.ForTestServer("http://127.0.0.1:8765")!;
        Assert.Equal("http://127.0.0.1:8765/repos/jf3tt/android-camera/releases/latest", test.LatestReleaseApi.AbsoluteUri);
        Assert.True(test.IsReleaseAsset(new Uri("http://127.0.0.1:8765/jf3tt/android-camera/releases/download/v0.5.0/" + Name), "v0.5.0", Name));
        Assert.False(test.IsReleaseAsset(new Uri("https://github.com/jf3tt/android-camera/releases/download/v0.5.0/" + Name), "v0.5.0", Name));
        Assert.False(test.IsAllowedRedirect(new Uri("http://127.0.0.1:9999/x")));
        Assert.False(test.IsAllowedRedirect(new Uri("https://objects.githubusercontent.com/x")));
    }

    [Fact]
    public void Unset_variable_means_github()
    {
        Assert.Same(UpdateEndpoints.GitHub, UpdateEndpoints.FromEnvironment(null, out var rejected));
        Assert.False(rejected);
    }
}

public class ReleaseParserTests
{
    internal static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Fact]
    public void Reads_the_installer_and_checksum()
    {
        Assert.Equal(ReleaseParser.Result.Ok, ReleaseParser.TryParse(Fixture("release-latest.json"), UpdateEndpoints.GitHub, out var r));
        Assert.Equal("v0.5.0", r!.Tag);
        Assert.Equal("0.5.0", r.Version);
        Assert.Equal("AndroidCamera-0.5.0-win-x64-setup.exe", r.Setup.Name);
        Assert.Equal(1024, r.Setup.Size);
        Assert.Equal("AndroidCamera-0.5.0-win-x64-setup.exe.sha256", r.Checksum.Name);
        Assert.Equal("https://github.com/jf3tt/android-camera/releases/tag/v0.5.0", r.NotesUrl);
    }

    [Theory]
    [InlineData("release-prerelease.json", ReleaseParser.Result.NotStable)]
    [InlineData("release-draft.json", ReleaseParser.Result.NotStable)]
    [InlineData("release-foreign-asset.json", ReleaseParser.Result.NoInstaller)]
    [InlineData("release-other-repo.json", ReleaseParser.Result.NoInstaller)]
    [InlineData("release-no-checksum.json", ReleaseParser.Result.NoInstaller)]
    public void Ignores_releases_that_cannot_be_offered(string fixture, ReleaseParser.Result expected)
    {
        Assert.Equal(expected, ReleaseParser.TryParse(Fixture(fixture), UpdateEndpoints.GitHub, out var r));
        Assert.Null(r);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{\"tag_name\": \"nightly\", \"assets\": []}")]
    [InlineData("{\"tag_name\": 5}")]
    [InlineData("<html>rate limited</html>")]
    public void Rejects_garbage(string json) =>
        Assert.Equal(ReleaseParser.Result.Invalid, ReleaseParser.TryParse(json, UpdateEndpoints.GitHub, out _));

    [Fact]
    public void Foreign_notes_link_falls_back_to_the_releases_page()
    {
        var json = Fixture("release-latest.json").Replace("https://github.com/jf3tt/android-camera/releases/tag/v0.5.0", "https://evil.com/notes");
        Assert.Equal(ReleaseParser.Result.Ok, ReleaseParser.TryParse(json, UpdateEndpoints.GitHub, out var r));
        Assert.Equal("https://github.com/jf3tt/android-camera/releases", r!.NotesUrl);
    }
}

public class UpdateCheckerTests
{
    private static readonly string Api = UpdateEndpoints.GitHub.LatestReleaseApi.AbsoluteUri;
    private readonly FakeHttp _http = new();
    private readonly FixedTime _time = new(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));

    private UpdateChecker Checker(string current = "0.4.0") =>
        new(_http, UpdateEndpoints.GitHub, SemVersion.Parse(current), "test-agent", _time, NullLogger<UpdateChecker>.Instance);

    [Fact]
    public async Task Offers_a_newer_release_and_stores_the_etag()
    {
        _http.Routes[Api] = _ => FakeHttp.Response(200, ReleaseParserTests.Fixture("release-latest.json"), ("ETag", "W/\"abc\""));
        var (outcome, settings) = await Checker().CheckAsync(UpdateSettings.Defaults, default);
        Assert.Equal(CheckStatus.Available, outcome.Status);
        Assert.Equal("0.5.0", outcome.Release!.Version);
        Assert.False(outcome.IsSkipped);
        Assert.Equal("W/\"abc\"", settings.ETag);
        Assert.Equal(_time.Now, settings.LastCheck);
        Assert.NotNull(settings.Latest);
        var headers = _http.Requests.Single().Headers;
        Assert.Equal("application/vnd.github+json", headers["Accept"]);
        Assert.Equal("test-agent", headers["User-Agent"]);
        Assert.False(headers.ContainsKey("If-None-Match"));
        Assert.False(headers.ContainsKey("Authorization"));
    }

    [Theory]
    [InlineData("0.5.0")]
    [InlineData("0.6.0")]
    [InlineData("0.5.1-beta.1")]
    public async Task Same_or_newer_build_is_up_to_date(string current)
    {
        _http.Routes[Api] = _ => FakeHttp.Response(200, ReleaseParserTests.Fixture("release-latest.json"));
        var (outcome, _) = await Checker(current).CheckAsync(UpdateSettings.Defaults, default);
        Assert.Equal(CheckStatus.UpToDate, outcome.Status);
    }

    [Fact]
    public async Task Marks_the_skipped_version()
    {
        _http.Routes[Api] = _ => FakeHttp.Response(200, ReleaseParserTests.Fixture("release-latest.json"));
        var (outcome, _) = await Checker().CheckAsync(UpdateSettings.Defaults with { SkippedVersion = "0.5.0" }, default);
        Assert.Equal(CheckStatus.Available, outcome.Status);
        Assert.True(outcome.IsSkipped);
    }

    [Fact]
    public async Task Prerelease_numbers_reach_only_prerelease_builds()
    {
        var json = ReleaseParserTests.Fixture("release-latest.json").Replace("0.5.0", "0.5.0-rc.1");
        _http.Routes[Api] = _ => FakeHttp.Response(200, json);
        Assert.Equal(CheckStatus.UpToDate, (await Checker("0.4.0").CheckAsync(UpdateSettings.Defaults, default)).Outcome.Status);
        Assert.Equal(CheckStatus.Available, (await Checker("0.5.0-beta.2").CheckAsync(UpdateSettings.Defaults, default)).Outcome.Status);
    }

    [Theory]
    [InlineData("release-prerelease.json")]
    [InlineData("release-draft.json")]
    [InlineData("release-foreign-asset.json")]
    public async Task Ignores_prereleases_drafts_and_foreign_assets(string fixture)
    {
        _http.Routes[Api] = _ => FakeHttp.Response(200, ReleaseParserTests.Fixture(fixture));
        var (outcome, _) = await Checker().CheckAsync(UpdateSettings.Defaults, default);
        Assert.Equal(CheckStatus.UpToDate, outcome.Status);
        Assert.Null(outcome.Release);
    }

    [Fact]
    public async Task Not_modified_reuses_the_cached_release()
    {
        _http.Routes[Api] = h => h.TryGetValue("If-None-Match", out var e) && e == "\"v1\""
            ? FakeHttp.Response(304, "")
            : FakeHttp.Response(200, ReleaseParserTests.Fixture("release-latest.json"), ("ETag", "\"v1\""));
        var checker = Checker();
        var (_, settings) = await checker.CheckAsync(UpdateSettings.Defaults, default);
        _time.Now += TimeSpan.FromDays(1);
        var (outcome, after) = await checker.CheckAsync(settings, default);
        Assert.Equal(CheckStatus.Available, outcome.Status);
        Assert.Equal("0.5.0", outcome.Release!.Version);
        Assert.Equal(_time.Now, after.LastCheck);
        Assert.Equal("\"v1\"", _http.Requests[1].Headers["If-None-Match"]);
    }

    [Fact]
    public async Task Rate_limit_backs_off_until_the_reset_time_without_asking_again()
    {
        var reset = _time.Now.AddMinutes(37).ToUnixTimeSeconds();
        _http.Routes[Api] = _ => FakeHttp.Response(403, "{\"message\":\"API rate limit exceeded\"}",
            ("X-RateLimit-Remaining", "0"), ("X-RateLimit-Reset", reset.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var checker = Checker();
        var (outcome, settings) = await checker.CheckAsync(UpdateSettings.Defaults, default);
        Assert.Equal(CheckStatus.RateLimited, outcome.Status);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(reset), settings.RetryAfter);

        _time.Now += TimeSpan.FromMinutes(10);
        var (again, _) = await checker.CheckAsync(settings, default);
        Assert.Equal(CheckStatus.RateLimited, again.Status);
        Assert.Single(_http.Requests); // no request while backing off

        _time.Now += TimeSpan.FromMinutes(30);
        _http.Routes[Api] = _ => FakeHttp.Response(200, ReleaseParserTests.Fixture("release-latest.json"));
        var (later, cleared) = await checker.CheckAsync(settings, default);
        Assert.Equal(CheckStatus.Available, later.Status);
        Assert.Null(cleared.RetryAfter);
    }

    [Fact]
    public async Task Retry_after_and_bounds()
    {
        _http.Routes[Api] = _ => FakeHttp.Response(429, "", ("Retry-After", "120"));
        var (_, s1) = await Checker().CheckAsync(UpdateSettings.Defaults, default);
        Assert.Equal(_time.Now.AddSeconds(120), s1.RetryAfter);

        _http.Routes[Api] = _ => FakeHttp.Response(403, "", ("X-RateLimit-Remaining", "0"), ("X-RateLimit-Reset", "99999999999"));
        var (_, s2) = await Checker().CheckAsync(UpdateSettings.Defaults, default);
        Assert.Equal(_time.Now.AddDays(1), s2.RetryAfter); // never more than a day
    }

    [Fact]
    public async Task Offline_is_a_quiet_failure()
    {
        _http.Throw = new HttpRequestException("No such host is known.");
        var (outcome, settings) = await Checker().CheckAsync(UpdateSettings.Defaults, default);
        Assert.Equal(CheckStatus.Failed, outcome.Status);
        Assert.Same(UpdateSettings.Defaults, settings);
    }

    [Fact]
    public async Task Timeout_is_a_failure_but_cancellation_is_not_swallowed()
    {
        _http.Throw = new TaskCanceledException("timeout");
        Assert.Equal(CheckStatus.Failed, (await Checker().CheckAsync(UpdateSettings.Defaults, default)).Outcome.Status);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        _http.Throw = new OperationCanceledException(cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Checker().CheckAsync(UpdateSettings.Defaults, cts.Token));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(502)]
    public async Task Server_errors_back_off(int status)
    {
        _http.Routes[Api] = _ => FakeHttp.Response(status, "");
        var (outcome, settings) = await Checker().CheckAsync(UpdateSettings.Defaults, default);
        Assert.Equal(CheckStatus.Failed, outcome.Status);
        Assert.Equal(_time.Now.AddMinutes(30), settings.RetryAfter);
    }

    [Fact]
    public async Task No_release_yet_is_up_to_date()
    {
        var (outcome, _) = await Checker().CheckAsync(UpdateSettings.Defaults, default); // the fake answers 404
        Assert.Equal(CheckStatus.UpToDate, outcome.Status);
    }

    [Fact]
    public async Task Oversized_answer_is_rejected()
    {
        _http.Routes[Api] = _ => FakeHttp.Response(200, new string(' ', UpdateChecker.MaxApiBytes + 10));
        Assert.Equal(CheckStatus.Failed, (await Checker().CheckAsync(UpdateSettings.Defaults, default)).Outcome.Status);
    }
}

public sealed class UpdateDownloaderTests : IDisposable
{
    private const string Base = "https://github.com/jf3tt/android-camera/releases/download/v0.5.0/";
    private const string Name = "AndroidCamera-0.5.0-win-x64-setup.exe";
    private readonly FakeHttp _http = new();
    private readonly string _temp = Directory.CreateTempSubdirectory("acupdate-test-").FullName;
    private readonly byte[] _setup = RandomNumberGenerator.GetBytes(1024);

    public void Dispose() => Directory.Delete(_temp, true);

    private string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private ReleaseInfo Release(long? size = null) => new("v0.5.0", "0.5.0", "https://github.com/jf3tt/android-camera/releases/tag/v0.5.0",
        new ReleaseAsset(Name, Base + Name, size ?? _setup.Length), new ReleaseAsset(Name + ".sha256", Base + Name + ".sha256", 100));

    private UpdateDownloader Downloader() => new(_http, UpdateEndpoints.GitHub, "test-agent", NullLogger<UpdateDownloader>.Instance);

    private void Serve(byte[] setup, string checksum)
    {
        // GitHub answers asset downloads with a redirect to its storage host.
        _http.Routes[Base + Name] = _ => FakeHttp.Response(302, "", ("Location", "https://release-assets.githubusercontent.com/asset/setup?sig=1"));
        _http.Routes["https://release-assets.githubusercontent.com/asset/setup?sig=1"] = _ => FakeHttp.Response(200, setup);
        _http.Routes[Base + Name + ".sha256"] = _ => FakeHttp.Response(302, "", ("Location", "https://release-assets.githubusercontent.com/asset/sha?sig=1"));
        _http.Routes["https://release-assets.githubusercontent.com/asset/sha?sig=1"] = _ => FakeHttp.Response(200, checksum);
    }

    private bool NoFoldersLeft() => !Directory.EnumerateDirectories(_temp).Any();

    [Fact]
    public async Task Downloads_and_verifies_into_a_random_folder()
    {
        Serve(_setup, $"{Hash(_setup).ToUpperInvariant()}  {Name}\n");
        var progress = new List<double>();
        var installer = await Downloader().DownloadAsync(Release(), _temp, new SyncProgress(progress.Add), default);
        Assert.Equal(_setup, await File.ReadAllBytesAsync(installer.Path));
        Assert.Equal(Hash(_setup), installer.Sha256);
        Assert.StartsWith(UpdateDownloader.FolderPrefix, Path.GetFileName(installer.Folder));
        Assert.Equal(UpdateDownloader.FolderPrefix.Length + 16, Path.GetFileName(installer.Folder).Length);
        Assert.Equal(1.0, progress[^1]);
        var second = await Downloader().DownloadAsync(Release(), _temp, null, default);
        Assert.NotEqual(installer.Folder, second.Folder);
    }

    [Fact]
    public async Task Checksum_mismatch_deletes_the_download()
    {
        Serve(_setup, $"{Hash([1, 2, 3])}  {Name}");
        var e = await Assert.ThrowsAsync<UpdateException>(() => Downloader().DownloadAsync(Release(), _temp, null, default));
        Assert.Contains("checksum", e.Message);
        Assert.True(NoFoldersLeft());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a hash")]
    [InlineData("abc  AndroidCamera-0.5.0-win-x64-setup.exe")]
    public async Task Malformed_checksum_file_stops_before_downloading(string checksum)
    {
        Serve(_setup, checksum);
        await Assert.ThrowsAsync<UpdateException>(() => Downloader().DownloadAsync(Release(), _temp, null, default));
        Assert.DoesNotContain(_http.Requests, r => r.Url.AbsoluteUri.EndsWith(".exe", StringComparison.Ordinal));
        Assert.True(NoFoldersLeft());
    }

    [Fact]
    public async Task Checksum_for_another_file_is_rejected()
    {
        Serve(_setup, $"{Hash(_setup)}  AndroidCamera-0.4.0-win-x64-setup.exe");
        await Assert.ThrowsAsync<UpdateException>(() => Downloader().DownloadAsync(Release(), _temp, null, default));
    }

    [Fact]
    public async Task Larger_or_shorter_download_than_announced_is_rejected()
    {
        Serve(_setup, Hash(_setup));
        await Assert.ThrowsAsync<UpdateException>(() => Downloader().DownloadAsync(Release(size: 512), _temp, null, default));
        await Assert.ThrowsAsync<UpdateException>(() => Downloader().DownloadAsync(Release(size: 4096), _temp, null, default));
        Assert.True(NoFoldersLeft());
    }

    [Fact]
    public async Task Redirect_outside_github_is_refused()
    {
        Serve(_setup, Hash(_setup));
        _http.Routes[Base + Name] = _ => FakeHttp.Response(302, "", ("Location", "https://evil.example.com/setup.exe"));
        var e = await Assert.ThrowsAsync<UpdateException>(() => Downloader().DownloadAsync(Release(), _temp, null, default));
        Assert.Contains("outside GitHub", e.Message);
        Assert.DoesNotContain(_http.Requests, r => r.Url.Host == "evil.example.com");
        Assert.True(NoFoldersLeft());
    }

    [Fact]
    public async Task Downgrade_to_http_is_refused()
    {
        Serve(_setup, Hash(_setup));
        _http.Routes[Base + Name] = _ => FakeHttp.Response(302, "", ("Location", "http://release-assets.githubusercontent.com/asset/setup"));
        await Assert.ThrowsAsync<UpdateException>(() => Downloader().DownloadAsync(Release(), _temp, null, default));
    }

    [Fact]
    public async Task Redirect_loops_end()
    {
        Serve(_setup, Hash(_setup));
        _http.Routes[Base + Name] = _ => FakeHttp.Response(302, "", ("Location", Base + Name));
        await Assert.ThrowsAsync<UpdateException>(() => Downloader().DownloadAsync(Release(), _temp, null, default));
    }

    [Fact]
    public async Task Foreign_asset_url_is_never_requested()
    {
        var release = Release() with { Setup = new ReleaseAsset(Name, "https://evil.example.com/" + Name, _setup.Length) };
        Serve(_setup, Hash(_setup));
        await Assert.ThrowsAsync<UpdateException>(() => Downloader().DownloadAsync(release, _temp, null, default));
        Assert.DoesNotContain(_http.Requests, r => r.Url.Host == "evil.example.com");
    }

    [Fact]
    public async Task Offline_download_is_an_update_error()
    {
        _http.Throw = new HttpRequestException("offline");
        await Assert.ThrowsAsync<UpdateException>(() => Downloader().DownloadAsync(Release(), _temp, null, default));
    }

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF *f.exe\r\n", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("\uFEFF0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  f.exe", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdeg  f.exe", null)]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  g.exe", null)]
    public void Parses_sha256sum_lines(string text, string? expected) => Assert.Equal(expected, UpdateDownloader.ParseChecksum(text, "f.exe"));

    [Fact]
    public void Leftover_folders_are_removed()
    {
        Directory.CreateDirectory(Path.Combine(_temp, UpdateDownloader.FolderPrefix + "0011223344556677"));
        Directory.CreateDirectory(Path.Combine(_temp, "unrelated"));
        UpdateDownloader.DeleteLeftovers(_temp, NullLogger.Instance);
        Assert.Equal(["unrelated"], Directory.EnumerateDirectories(_temp).Select(Path.GetFileName));
    }

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}

public sealed class UpdateSettingsStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("acupdate-store-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void Round_trips_and_defaults()
    {
        var store = new JsonUpdateSettingsStore(Path.Combine(_dir, "update.json"));
        Assert.Equal(UpdateSettings.Defaults, store.Load());
        var s = UpdateSettings.Defaults with { AutoInstall = true, SkippedVersion = "0.5.0", LastCheck = DateTimeOffset.UnixEpoch, ETag = "W/\"x\"" };
        store.Save(s);
        Assert.Equal(s, store.Load());
        File.WriteAllText(Path.Combine(_dir, "update.json"), "{ broken");
        Assert.Equal(UpdateSettings.Defaults, store.Load());
    }

    [Fact]
    public void Defaults_check_but_never_install_on_their_own()
    {
        Assert.True(UpdateSettings.Defaults.AutoCheck);
        Assert.False(UpdateSettings.Defaults.AutoInstall);
    }
}

public class InstallerArgumentsTests
{
    [Fact]
    public void Silent_setup_restarts_the_app()
    {
        Assert.Equal("/SILENT /SUPPRESSMSGBOXES /NORESTART /NOCANCEL /UPDATERESTART", IInstallerLauncher.Arguments(new InstallOptions(false, false)));
        Assert.Equal("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NOCANCEL /UPDATERESTART=tray", IInstallerLauncher.Arguments(new InstallOptions(true, true)));
    }
}
