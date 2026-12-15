using System.Reflection;
using AndroidCamera.Core;
using AndroidCamera.Core.Updates;
using AndroidCamera.Infrastructure.Updates;
using AndroidCamera.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Serilog;

namespace AndroidCamera.App;

/// <summary>Registers and starts the in-app updater (see <see cref="UpdateViewModel"/>).</summary>
internal static class UpdateServices
{
    private static UpdateQuitSignal? _quitSignal;
    private static CancellationTokenSource? _stop;

    /// <summary>This build's version: the informational version without build metadata (0.4.0+abc123 → 0.4.0).</summary>
    public static SemVersion CurrentVersion()
    {
        var text = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return SemVersion.TryParse(text, out var v) ? v : SemVersion.Parse("0.0.0");
    }

    public static void AddUpdates(this IServiceCollection services, StartupContext s)
    {
        var current = CurrentVersion();
        var endpoints = UpdateEndpoints.FromEnvironment(Environment.GetEnvironmentVariable(UpdateEndpoints.TestServerVariable), out var rejected);
        if (rejected) Log.Warning("{Variable} is not a loopback URL and is ignored; updates come from GitHub", UpdateEndpoints.TestServerVariable);
        else if (endpoints.IsTestServer) Log.Warning("Updates come from the test server {Api}", endpoints.LatestReleaseApi);
        var userAgent = $"AndroidUSBCamera/{current} (+https://github.com/{UpdateEndpoints.Owner}/{UpdateEndpoints.Repository})";

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(endpoints);
        services.AddSingleton<IUpdateHttp, HttpUpdateTransport>();
        services.AddSingleton<IUpdateSettingsStore>(new JsonUpdateSettingsStore(Path.Combine(Path.GetDirectoryName(s.Paths.Preferences)!, "update.json")));
        services.AddSingleton(sp => new UpdateChecker(sp.GetRequiredService<IUpdateHttp>(), endpoints, current, userAgent,
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<UpdateChecker>>()));
        services.AddSingleton(sp => new UpdateDownloader(sp.GetRequiredService<IUpdateHttp>(), endpoints, userAgent, sp.GetRequiredService<ILogger<UpdateDownloader>>()));
        services.AddSingleton<IInstallerLauncher, InstallerLauncher>();
        services.AddSingleton(sp =>
        {
            var camera = sp.GetRequiredService<CameraController>();
            var shell = sp.GetRequiredService<ShellService>();
            return new UpdateHost(() => camera.Consumer == ConsumerState.InUse, () => shell.IsVisible, Path.GetTempPath());
        });
        services.AddSingleton<UpdateViewModel>();
    }

    /// <summary>Starts the checks and listens for Setup asking the app to quit.</summary>
    public static void Start(IServiceProvider services, ShellService shell, DispatcherQueue queue)
    {
        try
        {
            _quitSignal = new UpdateQuitSignal(() => queue.TryEnqueue(() =>
            {
                Log.Information("Setup asked the app to quit");
                shell.Exit();
            }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            Log.Warning(e, "Update quit signal unavailable; Setup will stop the app itself");
        }
        // Demo mode (screenshots) shows no update banner.
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DemoFrameSource.Variable))) return;
        _stop = new CancellationTokenSource();
        services.GetRequiredService<UpdateViewModel>().Start(_stop.Token);
    }
}
