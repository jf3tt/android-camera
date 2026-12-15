using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace AndroidCamera.Core.Updates;

/// <summary>A downloaded installer whose SHA-256 matched the release's .sha256 file.</summary>
public sealed record VerifiedInstaller(string Path, string Folder, string Sha256, ReleaseInfo Release);

/// <summary>
/// Downloads a release's Setup.exe into a new folder with a random name, checks its size and SHA-256 against the release's
/// .sha256 file, and deletes everything when anything does not match. Only URLs <see cref="UpdateEndpoints"/> allows are fetched,
/// on every redirect hop.
/// </summary>
public sealed class UpdateDownloader(IUpdateHttp http, UpdateEndpoints endpoints, string userAgent, ILogger<UpdateDownloader> log)
{
    /// <summary>Today's installer is about 60 MB.</summary>
    public const long MaxInstallerBytes = 400L << 20;
    private const int MaxChecksumBytes = 4096;
    private const int MaxRedirects = 5;

    /// <summary>Folders are named with this prefix under the temporary folder, so a later start can delete leftovers.</summary>
    public const string FolderPrefix = "AndroidCamera-update-";

    public async Task<VerifiedInstaller> DownloadAsync(ReleaseInfo release, string tempRoot, IProgress<double>? progress, CancellationToken ct)
    {
        if (!SemVersion.TryParse(release.Version, out var version) ||
            release.Setup.Name != ReleaseInfo.SetupName(version) || release.Checksum.Name != release.Setup.Name + ".sha256")
            throw new UpdateException("The release does not contain the expected installer.");
        if (release.Setup.Size <= 0 || release.Setup.Size > MaxInstallerBytes)
            throw new UpdateException("The installer in the release has an unexpected size.");

        var expected = await DownloadChecksumAsync(release, ct).ConfigureAwait(false);

        var folder = Path.Combine(tempRoot, FolderPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant());
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, release.Setup.Name);
        try
        {
            var actual = await DownloadFileAsync(release, path, progress, ct).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(actual), Convert.FromHexString(expected)))
            {
                log.LogWarning("Update: SHA-256 mismatch for {File}: expected {Expected}, got {Actual}", release.Setup.Name, expected, actual);
                throw new UpdateException("The downloaded installer does not match its checksum, so it was deleted and not run.");
            }
            log.LogInformation("Update: downloaded and verified {File} ({Sha256})", release.Setup.Name, actual);
            return new VerifiedInstaller(path, folder, actual, release);
        }
        catch
        {
            TryDeleteFolder(folder, log);
            throw;
        }
    }

    private async Task<string> DownloadChecksumAsync(ReleaseInfo release, CancellationToken ct)
    {
        using var response = await OpenAsync(release, release.Checksum, ct).ConfigureAwait(false);
        var buffer = new byte[MaxChecksumBytes + 1];
        var total = 0;
        int n;
        while (total < buffer.Length && (n = await response.Body.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false)) > 0) total += n;
        if (total > MaxChecksumBytes) throw new UpdateException("The checksum file in the release is not valid.");
        return ParseChecksum(Encoding.ASCII.GetString(buffer, 0, total), release.Setup.Name)
               ?? throw new UpdateException("The checksum file in the release is not valid.");
    }

    /// <summary>
    /// The first line of a .sha256 file: <c>&lt;64 hex digits&gt;</c>, optionally followed by the file name (sha256sum format,
    /// "*" for binary mode). Returns the hash in lower case, or null when the line is malformed or names another file.
    /// </summary>
    public static string? ParseChecksum(string text, string fileName)
    {
        var line = text.TrimStart('﻿').Split('\n')[0].Trim();
        var parts = line.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts[0].Length != 64) return null;
        foreach (var c in parts[0])
            if (!char.IsAsciiHexDigit(c)) return null;
        if (parts.Length == 2)
        {
            var name = parts[1].Trim().TrimStart('*');
            if (!string.Equals(name, fileName, StringComparison.Ordinal)) return null;
        }
        return parts[0].ToLowerInvariant();
    }

    private async Task<string> DownloadFileAsync(ReleaseInfo release, string path, IProgress<double>? progress, CancellationToken ct)
    {
        var size = release.Setup.Size;
        using var response = await OpenAsync(release, release.Setup, ct).ConfigureAwait(false);
        if (response.ContentLength is { } length && length != size)
            throw new UpdateException("The installer download has an unexpected size.");

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
        {
            var buffer = new byte[81920];
            long total = 0;
            int n;
            double reported = -1;
            while ((n = await response.Body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                total += n;
                if (total > size) throw new UpdateException("The installer download is larger than the release says.");
                sha.AppendData(buffer, 0, n);
                await file.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                var fraction = (double)total / size;
                if (fraction - reported >= 0.01 || total == size)
                {
                    reported = fraction;
                    progress?.Report(fraction);
                }
            }
            if (total != size) throw new UpdateException("The installer download was incomplete.");
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>GETs a release asset, following only redirects the endpoints allow.</summary>
    private async Task<UpdateResponse> OpenAsync(ReleaseInfo release, ReleaseAsset asset, CancellationToken ct)
    {
        if (!Uri.TryCreate(asset.Url, UriKind.Absolute, out var url) || !endpoints.IsReleaseAsset(url, release.Tag, asset.Name))
            throw new UpdateException("The release points to a download outside this project, so it was not used.");
        var headers = new Dictionary<string, string> { ["User-Agent"] = userAgent, ["Accept"] = "application/octet-stream" };
        for (var hop = 0; ; hop++)
        {
            UpdateResponse response;
            try
            {
                response = await http.GetAsync(url, headers, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
            {
                throw new UpdateException("The download failed. Check the internet connection.", e);
            }
            if (response.Status == 200) return response;
            using (response)
            {
                if (!response.IsRedirect) throw new UpdateException($"The download failed (HTTP {response.Status}).");
                if (hop >= MaxRedirects) throw new UpdateException("The download was redirected too many times.");
                var location = response.Header("Location");
                if (location is null || !Uri.TryCreate(url, location, out var next) || !endpoints.IsAllowedRedirect(next))
                {
                    log.LogWarning("Update: refused redirect from {From} to {To}", url.GetLeftPart(UriPartial.Path), location);
                    throw new UpdateException("The download was redirected outside GitHub, so it was stopped.");
                }
                url = next;
            }
        }
    }

    /// <summary>Deletes one download folder; quietly leaves it when Setup still runs from it.</summary>
    public static void TryDeleteFolder(string folder, ILogger log)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.LogDebug(e, "Update: could not delete {Folder} yet", folder);
        }
    }

    /// <summary>Deletes the download folders earlier runs left in <paramref name="tempRoot"/> (the installer after a finished update).</summary>
    public static void DeleteLeftovers(string tempRoot, ILogger log)
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(tempRoot, FolderPrefix + "*"))
                TryDeleteFolder(dir, log);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.LogDebug(e, "Update: could not list {Folder}", tempRoot);
        }
    }
}
