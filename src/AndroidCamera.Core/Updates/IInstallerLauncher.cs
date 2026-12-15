namespace AndroidCamera.Core.Updates;

/// <summary>How Setup runs for an update.</summary>
/// <param name="VerySilent">No Setup window at all (automatic updates); otherwise a progress window only.</param>
/// <param name="RestartInTray">Start the updated app hidden in the tray rather than with its window.</param>
public sealed record InstallOptions(bool VerySilent, bool RestartInTray);

/// <summary>Starts a verified installer.</summary>
public interface IInstallerLauncher
{
    /// <summary>
    /// Checks the installer's hash once more (holding the file so it cannot change), starts it and completes with its exit code
    /// when it ends. On success Setup closes this application before it ends, so completing at all means it did not install.
    /// </summary>
    /// <exception cref="UpdateException">The file changed or Setup could not start.</exception>
    Task<int> RunAsync(VerifiedInstaller installer, InstallOptions options, CancellationToken cancellationToken);

    /// <summary>Inno Setup's command line for these options.</summary>
    static string Arguments(InstallOptions options) =>
        (options.VerySilent ? "/VERYSILENT" : "/SILENT") + " /SUPPRESSMSGBOXES /NORESTART /NOCANCEL " +
        (options.RestartInTray ? "/UPDATERESTART=tray" : "/UPDATERESTART");
}
