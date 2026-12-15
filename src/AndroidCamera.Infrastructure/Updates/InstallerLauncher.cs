using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using AndroidCamera.Core.Updates;
using Microsoft.Extensions.Logging;

namespace AndroidCamera.Infrastructure.Updates;

/// <summary>
/// Starts a verified Setup.exe. The file is opened without write or delete sharing and hashed again through that handle, so
/// nothing can swap it between the check and the start; the handle stays open while Setup runs. Setup is started normally
/// (not "run as administrator"): Inno Setup asks for elevation itself and can then start the updated app as the original,
/// non-elevated user.
/// </summary>
public sealed class InstallerLauncher(ILogger<InstallerLauncher> log) : IInstallerLauncher
{
    public async Task<int> RunAsync(VerifiedInstaller installer, InstallOptions options, CancellationToken cancellationToken)
    {
        FileStream locked;
        try
        {
            locked = new FileStream(installer.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new UpdateException("The downloaded installer could not be opened.", e);
        }
        await using (locked)
        {
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(locked, cancellationToken).ConfigureAwait(false)).ToLowerInvariant();
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(hash), Convert.FromHexString(installer.Sha256)))
                throw new UpdateException("The downloaded installer changed after it was checked, so it was not run.");

            var args = IInstallerLauncher.Arguments(options);
            log.LogInformation("Update: starting {Setup} {Args}", installer.Path, args);
            Process process;
            try
            {
                process = Process.Start(new ProcessStartInfo(installer.Path, args)
                {
                    UseShellExecute = true, // lets Windows show the UAC prompt Setup's manifest asks for
                    WorkingDirectory = installer.Folder,
                }) ?? throw new UpdateException("Setup could not be started.");
            }
            catch (Win32Exception e)
            {
                // 1223: the UAC prompt was declined.
                throw new UpdateException(e.NativeErrorCode == 1223 ? "The administrator prompt was declined, so nothing was installed." : "Setup could not be started: " + e.Message, e);
            }
            using (process)
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                return process.ExitCode;
            }
        }
    }
}
