namespace AndroidCamera.Infrastructure;

/// <summary>Where the application keeps its files.</summary>
public sealed record AppPaths(string Base, string Preferences, string LegacyPreferences)
{
    public const string FolderName = "AndroidCamera";

    /// <summary>%LOCALAPPDATA%\AndroidCamera: extracted runtime, filter DLL, log.</summary>
    public string LogFile => Path.Combine(Base, "androidcamera.log");

    public static AppPaths ForCurrentUser() => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), FolderName),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), FolderName, "settings.json"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AndroidCameraGo", "settings.json"));

    /// <summary>Everything in one folder, with no settings to import (demo mode).</summary>
    public static AppPaths InFolder(string folder) =>
        new(folder, Path.Combine(folder, "settings.json"), Path.Combine(folder, "settings.json"));

    /// <summary>The previous (Go) version stored its settings elsewhere; copy them once, the format is the same.</summary>
    public void ImportLegacyPreferences()
    {
        if (File.Exists(Preferences) || !File.Exists(LegacyPreferences)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Preferences)!);
        File.Copy(LegacyPreferences, Preferences);
    }
}
