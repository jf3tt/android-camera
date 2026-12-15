using System.Security.Cryptography;
using AndroidCamera.Core;
using Microsoft.Win32;

namespace AndroidCamera.Infrastructure;

/// <summary>
/// The DirectShow source filter that implements the virtual camera (x64): softcam
/// with third_party/softcam/softcam.patch. It is registered under HKCU, so no
/// administrator rights are needed. Only 64-bit applications see the camera,
/// because only a 64-bit build of the filter is shipped.
/// </summary>
public sealed class FilterRegistration(Func<byte[]> loadFilter, string classesRoot = @"Software\Classes")
{
    public const string Clsid = "{0BAF4DC7-17D2-4CF1-9571-358EB472BC9E}";
    /// <summary>CLSID_VideoInputDeviceCategory: applications enumerate cameras here.</summary>
    public const string VideoInputCategory = "{860BB310-5D01-11D0-BD3B-00A0C911CE86}";

    private string ClassKey => $@"{classesRoot}\CLSID\{Clsid}";
    private string ServerKey => $@"{ClassKey}\InprocServer32";
    private string InstanceKey => $@"{classesRoot}\CLSID\{VideoInputCategory}\Instance\{Clsid}";

    public static FilterRegistration FromEmbedded() => new(() =>
    {
        using var s = typeof(FilterRegistration).Assembly.GetManifestResourceStream("AndroidUSB.dll")
            ?? throw new FileNotFoundException("AndroidUSB.dll is not embedded");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    });

    /// <summary>
    /// Writes the DLL under a name derived from its contents (so a copy already
    /// loaded by Zoom or a browser is never overwritten) and registers it for the
    /// current user. Returns the DLL path.
    /// </summary>
    public string Install(string baseDir)
    {
        var filter = loadFilter();
        var hash = SHA256.HashData(filter);
        var path = Path.Combine(baseDir, $"AndroidUSB-{Convert.ToHexStringLower(hash)[..16]}.dll");
        if (!File.Exists(path) || !SHA256.HashData(File.ReadAllBytes(path)).AsSpan().SequenceEqual(hash))
            AtomicFile.WriteAllBytes(path, filter);
        Register(path);
        RemoveOldFilters(baseDir, path);
        return path;
    }

    private void Register(string dll)
    {
        foreach (var (key, name, value) in new (string, string, string)[]
        {
            (ServerKey, "", dll),
            (ServerKey, "ThreadingModel", "Both"),
            (ClassKey, "", Messages.AppTitle),
            (InstanceKey, "CLSID", Clsid),
            (InstanceKey, "FriendlyName", Messages.AppTitle),
        })
        {
            try { SetString(key, name, value); }
            catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                throw new IOException($"registry {key}: {e.Message}", e);
            }
        }
    }

    /// <summary>Writes a value only when it differs, so normal launches leave the registry untouched.</summary>
    private static void SetString(string path, string name, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true);
        if (key.GetValue(name) is string current && current == value) return;
        key.SetValue(name, value, RegistryValueKind.String);
    }

    public bool IsRegistered()
    {
        using var key = Registry.CurrentUser.OpenSubKey(ServerKey);
        return key?.GetValue("") is string path && File.Exists(path);
    }

    /// <summary>Removes the camera from the system and deletes the DLLs that are not in use.</summary>
    public void Unregister(string baseDir)
    {
        var errors = new List<Exception>();
        foreach (var key in new[] { InstanceKey, ServerKey, ClassKey })
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false); }
            catch (Exception e) { errors.Add(new IOException($"registry {key}: {e.Message}", e)); }
        }
        RemoveOldFilters(baseDir, "");
        if (errors.Count > 0) throw new AggregateException(errors);
    }

    private static void RemoveOldFilters(string baseDir, string keep)
    {
        if (!Directory.Exists(baseDir)) return;
        foreach (var file in Directory.EnumerateFiles(baseDir, "AndroidUSB-*.dll"))
        {
            if (string.Equals(file, keep, StringComparison.OrdinalIgnoreCase)) continue;
            try { File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* loaded by another process */ }
        }
    }
}
