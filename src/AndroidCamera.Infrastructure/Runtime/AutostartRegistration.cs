using AndroidCamera.Core;
using AndroidCamera.Core.Abstractions;
using Microsoft.Win32;

namespace AndroidCamera.Infrastructure;

/// <summary>The "Start with Windows" entry: the Run key holds this executable, starting in the tray.</summary>
public sealed class AutostartRegistration(string executablePath, string runKey = @"Software\Microsoft\Windows\CurrentVersion\Run")
{
    private const string ValueName = Messages.AppTitle;

    public static AutostartRegistration ForCurrentProcess() =>
        new(Environment.ProcessPath ?? throw new InvalidOperationException("the executable path is unknown"));

    private string Command => $"\"{executablePath}\" --tray";

    public bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(runKey);
        return key?.GetValue(ValueName) is string v && string.Equals(v, Command, StringComparison.OrdinalIgnoreCase);
    }

    public void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(runKey, writable: true);
        if (enabled) key.SetValue(ValueName, Command, RegistryValueKind.String);
        else key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}

/// <summary>Persists accepted settings: the autostart entry first, then the file.</summary>
public sealed class PreferencesPersistence(IPreferencesStore store, AutostartRegistration autostart) : IPreferencesPersistence
{
    public void Persist(Preferences old, Preferences next)
    {
        if (next.Autostart != autostart.IsEnabled()) autostart.Set(next.Autostart);
        store.Save(next);
    }
}
