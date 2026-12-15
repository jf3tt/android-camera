using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace AndroidCamera.Infrastructure;

/// <summary>Where the extracted scrcpy bundle lives. <c>ADB</c> in the environment can point to another adb.</summary>
public sealed record ScrcpyLocation(string Directory, string Adb)
{
    public const string Version = "5.0.1";
    public string ScrcpyExe => Path.Combine(Directory, "scrcpy.exe");
    public string ServerFile => Path.Combine(Directory, "scrcpy-server");

    /// <summary>
    /// Prefers an adb chosen explicitly through %ADB%, otherwise the one bundled
    /// with scrcpy, which always matches the server version.
    /// </summary>
    public static string ResolveAdb(string directory, string? adbEnvironment, ILogger? log = null)
    {
        if (!string.IsNullOrEmpty(adbEnvironment))
        {
            if (File.Exists(adbEnvironment)) return adbEnvironment;
            log?.LogWarning("Ignoring ADB={Adb}: not a file", adbEnvironment);
        }
        return Path.Combine(directory, "adb.exe");
    }
}

/// <summary>
/// Extracts the embedded official scrcpy Windows build, with its server replaced by ours when one is given (third_party/scrcpy:
/// the same version plus white balance and focus options).
/// </summary>
public sealed class ScrcpyRuntime(Func<Stream> openBundle, ILogger<ScrcpyRuntime> log, Func<Stream>? openServer = null)
{
    private static readonly string[] RequiredFiles = ["scrcpy.exe", "scrcpy-server", "adb.exe"];

    public static ScrcpyRuntime FromEmbedded(ILogger<ScrcpyRuntime> log) => new(() =>
        typeof(ScrcpyRuntime).Assembly.GetManifestResourceStream("scrcpy.zip")
        ?? throw new FileNotFoundException("scrcpy.zip is not embedded: run scripts/fetch-scrcpy.ps1 and rebuild"), log,
        () => typeof(ScrcpyRuntime).Assembly.GetManifestResourceStream("scrcpy-server")
        ?? throw new FileNotFoundException("scrcpy-server is not embedded"));

    /// <summary>
    /// Extracts the bundle once into a directory named after its hash. The
    /// directory is published with a single rename, so if it exists it is
    /// complete, and a changed bundle can never be mistaken for the old one.
    /// </summary>
    public string EnsureExtracted(string baseDir)
    {
        Directory.CreateDirectory(baseDir);
        string name;
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            using (var bundle = openBundle()) hash.AppendData(SHA256.HashData(bundle));
            if (openServer is not null)
                using (var server = openServer()) hash.AppendData(SHA256.HashData(server));
            name = $"scrcpy-{ScrcpyLocation.Version}-{Convert.ToHexStringLower(hash.GetHashAndReset())[..12]}";
        }
        var dest = Path.Combine(baseDir, name);
        if (Directory.Exists(dest)) return dest;

        var tmp = Path.Combine(baseDir, "extract-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        try
        {
            using (var bundle = openBundle()) Unpack(bundle, tmp);
            if (openServer is not null)
            {
                using var server = openServer();
                using var file = File.Create(Path.Combine(tmp, "scrcpy-server"));
                server.CopyTo(file);
            }
            try
            {
                Directory.Move(tmp, dest);
            }
            catch (IOException) when (Directory.Exists(dest))
            {
                // Another instance may have won the race; its copy is just as good.
            }
        }
        finally
        {
            if (Directory.Exists(tmp)) TryDelete(tmp);
        }
        RemoveStale(baseDir, "scrcpy-", name);
        return dest;
    }

    /// <summary>Flattens the archive (scrcpy ships everything in one top-level folder).</summary>
    internal static void Unpack(Stream data, string dir)
    {
        using var zip = new ZipArchive(data, ZipArchiveMode.Read);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/')) continue;
            var name = Path.GetFileName(entry.FullName.Replace('/', Path.DirectorySeparatorChar));
            if (name == "" || name is "." or "..") throw new InvalidDataException($"invalid path \"{entry.FullName}\"");
            if (!seen.Add(name)) throw new InvalidDataException($"duplicate file \"{name}\"");
            entry.ExtractToFile(Path.Combine(dir, name), overwrite: false);
        }
        foreach (var required in RequiredFiles)
            if (!seen.Contains(required)) throw new InvalidDataException($"{required} is missing");
    }

    /// <summary>
    /// Deletes old versions with the given prefix. A directory still in use (for
    /// example by a running adb server) cannot be renamed on Windows, so it is
    /// skipped and retried on a later launch; renaming first means a partially
    /// deleted directory never keeps a valid-looking name.
    /// </summary>
    internal void RemoveStale(string baseDir, string prefix, string keep)
    {
        foreach (var dir in Directory.EnumerateDirectories(baseDir))
        {
            var name = Path.GetFileName(dir);
            if (name == keep || !(name.StartsWith(prefix, StringComparison.Ordinal) || name.StartsWith("stale-", StringComparison.Ordinal))) continue;
            var old = dir;
            if (!name.StartsWith("stale-", StringComparison.Ordinal))
            {
                var trash = Path.Combine(baseDir, "stale-" + Guid.NewGuid().ToString("N")[..8]);
                try { Directory.Move(old, trash); } catch (IOException) { continue; } catch (UnauthorizedAccessException) { continue; }
                old = trash;
            }
            if (!TryDelete(old)) log.LogWarning("Cannot remove {Directory} yet; will retry on a later launch", old);
        }
    }

    private static bool TryDelete(string dir)
    {
        try { Directory.Delete(dir, true); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
