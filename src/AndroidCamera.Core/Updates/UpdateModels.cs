using System.Text.Json;
using System.Text.Json.Serialization;

namespace AndroidCamera.Core.Updates;

/// <summary>One downloadable file of a release.</summary>
public sealed record ReleaseAsset(string Name, string Url, long Size);

/// <summary>The parts of a GitHub release the updater uses: the version and the Setup.exe with its .sha256 file.</summary>
public sealed record ReleaseInfo(string Tag, string Version, string NotesUrl, ReleaseAsset Setup, ReleaseAsset Checksum)
{
    [JsonIgnore]
    public SemVersion SemVersion => Updates.SemVersion.Parse(Version);

    /// <summary>The installer file name the release workflow produces for a version.</summary>
    public static string SetupName(SemVersion version) => $"AndroidCamera-{version}-win-x64-setup.exe";
}

/// <summary>Updater settings and state, kept in update.json next to settings.json.</summary>
public sealed record UpdateSettings
{
    /// <summary>Check GitHub at startup and once a day.</summary>
    public bool AutoCheck { get; init; } = true;
    /// <summary>Install without asking while no application uses the camera (needs the UAC prompt to be accepted, or it fails silently).</summary>
    public bool AutoInstall { get; init; }
    /// <summary>A version the user chose to skip; newer ones are offered again.</summary>
    public string SkippedVersion { get; init; } = "";
    public DateTimeOffset? LastCheck { get; init; }
    /// <summary>GitHub's rate limit (or an error) asked to wait until then.</summary>
    public DateTimeOffset? RetryAfter { get; init; }
    /// <summary>ETag of the last API answer, sent back as If-None-Match (a 304 does not count against the rate limit).</summary>
    public string ETag { get; init; } = "";
    /// <summary>The release that answer described, used when GitHub replies 304 Not Modified.</summary>
    public ReleaseInfo? Latest { get; init; }
    /// <summary>Set when Setup is started: the version being replaced and the one being installed, so the next start can tell how it went.</summary>
    public string PendingFrom { get; init; } = "";
    public string PendingTo { get; init; } = "";

    public static UpdateSettings Defaults { get; } = new();
}

/// <summary>Reads and writes <see cref="UpdateSettings"/>.</summary>
public interface IUpdateSettingsStore
{
    UpdateSettings Load();
    void Save(UpdateSettings settings);
}

/// <summary>update.json. A missing or broken file means defaults; it holds nothing secret.</summary>
public sealed class JsonUpdateSettingsStore(string path) : IUpdateSettingsStore
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };

    public UpdateSettings Load()
    {
        try
        {
            var s = JsonSerializer.Deserialize<UpdateSettings>(File.ReadAllText(path), Json) ?? UpdateSettings.Defaults;
            // Normalise nulls a hand-edited file could contain.
            return s with { SkippedVersion = s.SkippedVersion ?? "", ETag = s.ETag ?? "", PendingFrom = s.PendingFrom ?? "", PendingTo = s.PendingTo ?? "" };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return UpdateSettings.Defaults;
        }
    }

    public void Save(UpdateSettings settings) => AtomicFile.WriteAllText(path, JsonSerializer.Serialize(settings, Json));
}

/// <summary>A failed update step, with a message for the user.</summary>
public sealed class UpdateException(string message, Exception? inner = null) : Exception(message, inner);
