using AndroidCamera.Core;
using AndroidCamera.Core.Abstractions;
using AndroidCamera.Infrastructure.Processes;
using Microsoft.Extensions.Logging;

namespace AndroidCamera.Infrastructure.Android;

/// <summary>adb and scrcpy from the extracted bundle. Always targets the single USB device (<c>-d</c>).</summary>
public sealed class AdbClient(ScrcpyLocation scrcpy, ILogger<AdbClient> log) : IAndroidTools
{
    public string AdbPath => scrcpy.Adb;

    /// <summary>Runs <c>adb -d args</c> and returns its trimmed combined output; throws <see cref="AdbException"/> on failure.</summary>
    public async Task<string> RunAdbAsync(CancellationToken ct, params string[] args)
    {
        ProcessRunner.Result result;
        try
        {
            result = await ProcessRunner.RunAsync(scrcpy.Adb, ["-d", .. args], ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
        {
            throw new AdbException($"adb {args[0]}: {e.Message}", e);
        }
        var text = result.Output.Trim();
        if (result.ExitCode != 0)
            throw new AdbException(text == "" ? $"adb {args[0]}: exit code {result.ExitCode}" : $"adb {args[0]}: {text}");
        return text;
    }

    /// <summary>Starts adb without waiting (the scrcpy server runs in <c>adb shell</c> for the whole stream).</summary>
    public System.Diagnostics.Process StartAdb(params string[] args) =>
        ProcessRunner.StartHidden(scrcpy.Adb, ["-d", .. args]);

    /// <summary>A best-effort command that must not hang shutdown.</summary>
    public async Task CleanupAsync(params string[] args)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await RunAdbAsync(cts.Token, args).ConfigureAwait(false); }
        catch (Exception e) { log.LogWarning("Cleanup failed: {Reason}", e.Message); }
    }

    public async Task<ScrcpyListing> ListAsync(string option, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var env = new Dictionary<string, string> { ["ADB"] = scrcpy.Adb };
            var result = await ProcessRunner.RunAsync(scrcpy.ScrcpyExe, ["-d", option], cts.Token, env).ConfigureAwait(false);
            if (result.ExitCode == 0) return new ScrcpyListing(result.Output, null);
            var line = TailBuffer.LastLineOf(result.Output);
            return new ScrcpyListing(result.Output, line != "" ? $"{Messages.CheckFailed}: {line}" : $"{Messages.CheckFailed}: exit code {result.ExitCode}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ScrcpyListing("", $"{Messages.CheckFailed}: timed out");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
        {
            return new ScrcpyListing("", $"{Messages.CheckFailed}: {e.Message}");
        }
    }
}

public sealed class AdbException(string message, Exception? inner = null) : Exception(message, inner);
