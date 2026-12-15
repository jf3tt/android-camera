using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace AndroidCamera.Core.Updates;

public enum CheckStatus
{
    /// <summary>A newer version with an installer is available (it may still be the skipped one; see <see cref="CheckOutcome.IsSkipped"/>).</summary>
    Available,
    UpToDate,
    /// <summary>GitHub's rate limit (or an earlier one still in force); nothing was asked.</summary>
    RateLimited,
    /// <summary>Offline, a server error or an unreadable answer.</summary>
    Failed,
}

public sealed record CheckOutcome(CheckStatus Status, ReleaseInfo? Release, string Message, bool IsSkipped = false);

/// <summary>
/// Asks GitHub for the latest release (no token: 60 requests an hour per address, so the ETag is sent back and a 304 costs
/// nothing), and decides whether it is newer than this build. Errors and being offline are results, never exceptions.
/// </summary>
public sealed class UpdateChecker(IUpdateHttp http, UpdateEndpoints endpoints, SemVersion current, string userAgent, TimeProvider time, ILogger<UpdateChecker> log)
{
    /// <summary>The latest-release answer is a few KB; anything far bigger is not GitHub's.</summary>
    public const int MaxApiBytes = 1 << 20;
    private static readonly TimeSpan DefaultBackoff = TimeSpan.FromHours(1);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(24);

    public SemVersion Current { get; } = current;

    /// <summary>Checks and returns the outcome with the settings to store (ETag, cached release, time of the check, back-off).</summary>
    public async Task<(CheckOutcome Outcome, UpdateSettings Settings)> CheckAsync(UpdateSettings settings, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (settings.RetryAfter is { } retry && retry > now)
            return (new CheckOutcome(CheckStatus.RateLimited, null, RateLimitedText(retry)), settings);

        var headers = new Dictionary<string, string>
        {
            ["Accept"] = "application/vnd.github+json",
            ["X-GitHub-Api-Version"] = "2022-11-28",
            ["User-Agent"] = userAgent,
        };
        if (settings.ETag.Length > 0 && settings.Latest is not null) headers["If-None-Match"] = settings.ETag;

        UpdateResponse response;
        try
        {
            response = await http.GetAsync(endpoints.LatestReleaseApi, headers, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            log.LogInformation("Update check: no connection ({Error})", e.Message);
            return (new CheckOutcome(CheckStatus.Failed, null, "Could not reach GitHub. Check the internet connection."), settings);
        }

        using (response)
        {
            switch (response.Status)
            {
                case 304 when settings.Latest is not null:
                    settings = settings with { LastCheck = now, RetryAfter = null };
                    return (Decide(settings.Latest, settings), settings);

                case 200:
                    string body;
                    try
                    {
                        body = await ReadLimitedAsync(response.Body, MaxApiBytes, ct).ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is IOException or HttpRequestException or InvalidDataException || (e is OperationCanceledException && !ct.IsCancellationRequested))
                    {
                        log.LogInformation("Update check: reading the answer failed ({Error})", e.Message);
                        return (new CheckOutcome(CheckStatus.Failed, null, "The answer from GitHub could not be read."), settings);
                    }
                    var parsed = ReleaseParser.TryParse(body, endpoints, out var release);
                    settings = settings with { LastCheck = now, RetryAfter = null, ETag = response.Header("ETag") ?? "", Latest = release };
                    switch (parsed)
                    {
                        case ReleaseParser.Result.Ok:
                            return (Decide(release!, settings), settings);
                        case ReleaseParser.Result.NotStable:
                        case ReleaseParser.Result.NoInstaller:
                            log.LogInformation("Update check: latest release not installable ({Result})", parsed);
                            return (new CheckOutcome(CheckStatus.UpToDate, null, UpToDateText), settings with { ETag = "" });
                        default:
                            log.LogWarning("Update check: unreadable release information");
                            return (new CheckOutcome(CheckStatus.Failed, null, "GitHub sent release information that could not be read."), settings with { ETag = "" });
                    }

                case 404: // no release published yet
                    settings = settings with { LastCheck = now, RetryAfter = null, ETag = "", Latest = null };
                    return (new CheckOutcome(CheckStatus.UpToDate, null, UpToDateText), settings);

                case 403 or 429:
                    var until = RateLimitEnd(response, now);
                    log.LogInformation("Update check: rate limited until {Until}", until);
                    settings = settings with { RetryAfter = until };
                    return (new CheckOutcome(CheckStatus.RateLimited, null, RateLimitedText(until)), settings);

                default:
                    log.LogInformation("Update check: HTTP {Status}", response.Status);
                    settings = settings with { RetryAfter = response.Status >= 500 ? now + TimeSpan.FromMinutes(30) : settings.RetryAfter };
                    return (new CheckOutcome(CheckStatus.Failed, null, $"GitHub answered with an error (HTTP {response.Status})."), settings);
            }
        }
    }

    public const string UpToDateText = "You have the latest version.";

    private CheckOutcome Decide(ReleaseInfo release, UpdateSettings settings)
    {
        if (!SemVersion.TryParse(release.Version, out var latest)) return new CheckOutcome(CheckStatus.UpToDate, null, UpToDateText);
        // A release numbered as a pre-release (1.2.0-rc.1) only reaches builds that are pre-releases themselves.
        if (latest <= Current || (latest.IsPrerelease && !Current.IsPrerelease))
            return new CheckOutcome(CheckStatus.UpToDate, null, UpToDateText);
        var skipped = SemVersion.TryParse(settings.SkippedVersion, out var s) && s == latest;
        return new CheckOutcome(CheckStatus.Available, release, $"Version {latest} is available.", skipped);
    }

    /// <summary>X-RateLimit-Reset (epoch seconds) when the limit is used up, else Retry-After, else an hour; at most a day away.</summary>
    internal static DateTimeOffset RateLimitEnd(UpdateResponse r, DateTimeOffset now)
    {
        DateTimeOffset until = now + DefaultBackoff;
        if (r.Header("X-RateLimit-Remaining") == "0" &&
            long.TryParse(r.Header("X-RateLimit-Reset"), NumberStyles.None, CultureInfo.InvariantCulture, out var reset))
            until = DateTimeOffset.FromUnixTimeSeconds(reset);
        else if (int.TryParse(r.Header("Retry-After"), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            until = now + TimeSpan.FromSeconds(seconds);
        if (until < now + TimeSpan.FromMinutes(1)) until = now + TimeSpan.FromMinutes(1);
        if (until > now + MaxBackoff) until = now + MaxBackoff;
        return until;
    }

    private string RateLimitedText(DateTimeOffset until) =>
        $"GitHub limits how often updates can be checked. Try again after {until.ToLocalTime().ToString("t", CultureInfo.CurrentCulture)}.";

    private static async Task<string> ReadLimitedAsync(Stream body, int max, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int n;
        while ((n = await body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + n > max) throw new InvalidDataException("answer too large");
            buffer.Write(chunk, 0, n);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }
}
