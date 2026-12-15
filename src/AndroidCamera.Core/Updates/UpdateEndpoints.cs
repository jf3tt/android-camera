namespace AndroidCamera.Core.Updates;

/// <summary>
/// Where updates come from and which URLs the updater may touch. Normally only GitHub over HTTPS: the API of
/// <c>jf3tt/android-camera</c>, its release download URLs and the GitHub hosts those redirect to.
/// For testing, <see cref="TestServerVariable"/> can point the updater at a local server; only a loopback address is
/// accepted, so the variable can never send the updater to another machine.
/// </summary>
public sealed class UpdateEndpoints
{
    public const string Owner = "jf3tt";
    public const string Repository = "android-camera";

    /// <summary>Environment variable with a loopback base URL (for example <c>http://127.0.0.1:8765</c>) that replaces GitHub. Debugging only.</summary>
    public const string TestServerVariable = "ANDROIDCAMERA_UPDATE_TEST_SERVER";

    /// <summary>Hosts a GitHub release download may redirect to (the asset storage).</summary>
    private static readonly string[] GitHubDownloadHosts = ["github.com", "release-assets.githubusercontent.com", "objects.githubusercontent.com"];

    private readonly Uri? _testBase;

    private UpdateEndpoints(Uri apiBase, Uri downloadBase, Uri? testBase)
    {
        _testBase = testBase;
        LatestReleaseApi = new Uri(apiBase, $"repos/{Owner}/{Repository}/releases/latest");
        DownloadBase = downloadBase;
    }

    /// <summary>The real thing.</summary>
    public static UpdateEndpoints GitHub { get; } =
        new(new Uri("https://api.github.com/"), new Uri($"https://github.com/{Owner}/{Repository}/releases/download/"), null);

    public Uri LatestReleaseApi { get; }

    /// <summary>Release assets must sit right under this URL: <c>&lt;base&gt;&lt;tag&gt;/&lt;file&gt;</c>.</summary>
    public Uri DownloadBase { get; }

    public bool IsTestServer => _testBase is not null;

    /// <summary>The release page base, for the "release notes" link of a release without one.</summary>
    public string ReleasesPage => IsTestServer ? _testBase!.ToString() : $"https://github.com/{Owner}/{Repository}/releases";

    /// <summary>A local test server (loopback only, http or https), or null when <paramref name="baseUrl"/> is anything else.</summary>
    public static UpdateEndpoints? ForTestServer(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || !Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme is not ("http" or "https") || !uri.IsLoopback || uri.UserInfo.Length > 0) return null;
        if (!IsLoopbackHost(uri.Host)) return null;
        var root = new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
        return new UpdateEndpoints(root, new Uri(root, $"{Owner}/{Repository}/releases/download/"), root);
    }

    /// <summary>GitHub, unless the test variable holds a loopback URL. A non-loopback value is ignored (and reported through <paramref name="rejected"/>).</summary>
    public static UpdateEndpoints FromEnvironment(string? testServer, out bool rejected)
    {
        rejected = false;
        if (string.IsNullOrWhiteSpace(testServer)) return GitHub;
        var test = ForTestServer(testServer);
        rejected = test is null;
        return test ?? GitHub;
    }

    // "localhost" resolves through the hosts file, so only literal addresses and the name itself are trusted.
    private static bool IsLoopbackHost(string host) => host is "127.0.0.1" or "localhost" or "[::1]" or "::1";

    /// <summary>Whether a release asset URL from the API is the expected file of this repository's release <paramref name="tag"/>.</summary>
    public bool IsReleaseAsset(Uri url, string tag, string fileName)
    {
        if (!IsSafeShape(url)) return false;
        var expected = new Uri(DownloadBase, Uri.EscapeDataString(tag) + "/" + Uri.EscapeDataString(fileName));
        return Uri.Compare(url, expected, UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped, StringComparison.Ordinal) == 0
               && url.Query.Length == 0 && url.Fragment.Length == 0;
    }

    /// <summary>Whether a redirect of a download may be followed.</summary>
    public bool IsAllowedRedirect(Uri url)
    {
        if (!IsSafeShape(url)) return false;
        if (_testBase is not null) return SameOrigin(url, _testBase);
        return Array.Exists(GitHubDownloadHosts, h => string.Equals(url.Host, h, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A link to show the user (release notes): GitHub pages of this repository, or the test server.</summary>
    public bool IsAllowedPage(Uri url)
    {
        if (!IsSafeShape(url)) return false;
        if (_testBase is not null) return SameOrigin(url, _testBase);
        return string.Equals(url.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
               url.AbsolutePath.StartsWith($"/{Owner}/{Repository}/", StringComparison.Ordinal);
    }

    private bool IsSafeShape(Uri url)
    {
        if (!url.IsAbsoluteUri || url.UserInfo.Length > 0) return false;
        if (_testBase is not null) return SameOrigin(url, _testBase);
        return url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort;
    }

    private static bool SameOrigin(Uri a, Uri b) =>
        a.Scheme == b.Scheme && a.Port == b.Port && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase);
}
