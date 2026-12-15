using System.Text.Json;

namespace AndroidCamera.Core.Updates;

/// <summary>Turns a GitHub "get the latest release" answer into a <see cref="ReleaseInfo"/>.</summary>
public static class ReleaseParser
{
    public enum Result
    {
        Ok,
        /// <summary>Marked as a draft or a pre-release on GitHub: never offered. (A pre-release version number in a normal
        /// release is decided by <see cref="UpdateChecker"/>: only builds that are pre-releases themselves get it.)</summary>
        NotStable,
        /// <summary>The release has no installer for this version (or its .sha256), or the asset URLs are not this repository's.</summary>
        NoInstaller,
        Invalid,
    }

    public static Result TryParse(string json, UpdateEndpoints endpoints, out ReleaseInfo? release)
    {
        release = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Result.Invalid;
            if (Bool(root, "draft") || Bool(root, "prerelease")) return Result.NotStable;
            var tag = Str(root, "tag_name");
            if (tag is null || !SemVersion.TryParse(tag, out var version)) return Result.Invalid;

            var setupName = ReleaseInfo.SetupName(version);
            ReleaseAsset? setup = null, checksum = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    var name = Str(a, "name");
                    var url = Str(a, "browser_download_url");
                    if (name is null || url is null) continue;
                    var size = a.TryGetProperty("size", out var s) && s.TryGetInt64(out var n) ? n : -1;
                    if (name == setupName) setup = new ReleaseAsset(name, url, size);
                    else if (name == setupName + ".sha256") checksum = new ReleaseAsset(name, url, size);
                }
            }
            if (setup is null || checksum is null) return Result.NoInstaller;
            foreach (var asset in new[] { setup, checksum })
            {
                if (!Uri.TryCreate(asset.Url, UriKind.Absolute, out var u) || !endpoints.IsReleaseAsset(u, tag, asset.Name)) return Result.NoInstaller;
            }
            if (setup.Size <= 0 || setup.Size > UpdateDownloader.MaxInstallerBytes) return Result.NoInstaller;

            var notes = Str(root, "html_url");
            if (notes is null || !Uri.TryCreate(notes, UriKind.Absolute, out var notesUri) || !endpoints.IsAllowedPage(notesUri))
                notes = endpoints.ReleasesPage;
            release = new ReleaseInfo(tag, version.ToString(), notes, setup, checksum);
            return Result.Ok;
        }
        catch (JsonException)
        {
            return Result.Invalid;
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
