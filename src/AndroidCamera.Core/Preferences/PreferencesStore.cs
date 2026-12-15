using System.Text.Json;
using System.Text.Json.Nodes;
using AndroidCamera.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace AndroidCamera.Core;

/// <summary>
/// settings.json: the preferences with the endpoint stripped of credentials,
/// plus the credentials encrypted for the current Windows user (DPAPI) in "Secret".
/// </summary>
public sealed class JsonPreferencesStore(string path, ICredentialProtector? protector, ILogger<JsonPreferencesStore> log) : IPreferencesStore
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };

    private sealed record Credentials(string U, string? P, bool H);

    public Preferences Load()
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return Preferences.Defaults;
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Cannot read settings file {Path}", path);
            return Preferences.Defaults;
        }

        Preferences prefs;
        string secret = "";
        try
        {
            prefs = JsonSerializer.Deserialize<Preferences>(text, Json) ?? Preferences.Defaults;
            if (JsonNode.Parse(text) is JsonObject obj && obj.TryGetPropertyValue("Secret", out var node) && node is JsonValue v && v.TryGetValue<string>(out var s))
                secret = s;
        }
        catch (JsonException e)
        {
            log.LogWarning(e, "Ignoring invalid settings file {Path}", path);
            return Preferences.Defaults;
        }
        if (!prefs.IsValid())
        {
            log.LogWarning("Ignoring invalid settings file {Path}: values out of range", path);
            return Preferences.Defaults;
        }
        if (secret.Length > 0 && StreamUrl.TryParse(prefs.Endpoint, out var url))
        {
            try
            {
                var c = OpenCredentials(secret);
                prefs = prefs with { Endpoint = (url with { User = c.U, Password = c.H ? c.P ?? "" : null }).ToString() };
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Cannot decrypt the stored credentials");
            }
        }
        return prefs;
    }

    public void Save(Preferences preferences)
    {
        var secret = "";
        var stored = preferences;
        if (StreamUrl.TryParse(preferences.Endpoint, out var url))
        {
            if (url.HasUserInfo)
            {
                try { secret = SealCredentials(url); }
                catch (Exception e) { log.LogWarning(e, "Credentials not saved"); }
            }
            stored = preferences with { Endpoint = url.WithoutUserInfo().ToString() };
        }
        var obj = JsonSerializer.SerializeToNode(stored, Json)!.AsObject();
        if (secret.Length > 0) obj["Secret"] = secret;
        AtomicFile.WriteAllText(path, obj.ToJsonString(Json));
    }

    private string SealCredentials(StreamUrl url)
    {
        if (protector is null) throw new PlatformNotSupportedException("no credential protection available");
        var plain = JsonSerializer.SerializeToUtf8Bytes(new Credentials(url.User!, url.Password, url.Password is not null), Json);
        return Convert.ToBase64String(protector.Protect(plain));
    }

    private Credentials OpenCredentials(string secret)
    {
        if (protector is null) throw new PlatformNotSupportedException("no credential protection available");
        var plain = protector.Unprotect(Convert.FromBase64String(secret));
        return JsonSerializer.Deserialize<Credentials>(plain, Json) ?? throw new JsonException("empty credentials");
    }
}

/// <summary>Replaces a file so that readers never see a half-written one.</summary>
public static class AtomicFile
{
    public static void WriteAllText(string path, string text) => WriteAllBytes(path, new System.Text.UTF8Encoding(false).GetBytes(text));

    public static void WriteAllBytes(string path, byte[] data)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        try
        {
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }
}
