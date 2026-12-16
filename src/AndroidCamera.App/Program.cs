using AndroidCamera.Core;
using AndroidCamera.Infrastructure;
using AndroidCamera.Infrastructure.Android;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Serilog;

namespace AndroidCamera.App;

public static class Program
{
    private const string SingleInstanceName = @"Local\AndroidUsbCameraSettingsWindow";

    [STAThread]
    public static int Main(string[] args)
    {
        // Demo mode (DemoFrameSource) keeps its settings and log in %TEMP%\AndroidCameraDemo, away from the user's own.
        var paths = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DemoFrameSource.Variable))
            ? AppPaths.ForCurrentUser()
            : AppPaths.InFolder(Path.Combine(Path.GetTempPath(), "AndroidCameraDemo"));
        try
        {
            Directory.CreateDirectory(paths.Base);
            LogSetup.Configure(paths);
            // Background failures would otherwise end the process (or vanish) without a trace in the log.
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                if (e.ExceptionObject is Exception ex)
                {
                    if (string.IsNullOrEmpty(ex.StackTrace))
                        Log.Fatal(ex, "Unhandled AppDomain exception (IsTerminating={IsTerminating}){NewLine}{StackTrace}",
                            e.IsTerminating, Environment.NewLine, Environment.StackTrace);
                    else
                        Log.Fatal(ex, "Unhandled AppDomain exception (IsTerminating={IsTerminating})", e.IsTerminating);
                }
                else
                {
                    Log.Fatal("Unhandled AppDomain exception object (IsTerminating={IsTerminating}): {ExceptionObject}{NewLine}{StackTrace}",
                        e.IsTerminating, e.ExceptionObject, Environment.NewLine, Environment.StackTrace);
                }
                if (e.IsTerminating) Log.CloseAndFlush();
            };
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                if (string.IsNullOrEmpty(e.Exception.StackTrace))
                    Log.Fatal(e.Exception, "Unobserved task exception{NewLine}{StackTrace}", Environment.NewLine, Environment.StackTrace);
                else
                    Log.Fatal(e.Exception, "Unobserved task exception");
            };
            return Run(args, paths);
        }
        catch (Exception e)
        {
            Log.Fatal(e, "Fatal error");
            NativeMethods.Alert(e is CameraException or IOException or InvalidDataException ? e.Message : e.ToString(), NativeMethods.MB_ICONERROR);
            return 1;
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    private static int Run(string[] args, AppPaths paths)
    {
        var mode = "";
        if (args.Length > 1) throw new CameraException(CameraError.Other, Messages.Usage);
        if (args.Length == 1)
        {
            mode = args[0];
            if (mode is not ("--check" or "--unregister" or "--tray")) throw new CameraException(CameraError.Other, Messages.Usage);
        }

        if (mode == "--unregister")
        {
            Exception? failure = null;
            try { FilterRegistration.FromEmbedded().Unregister(paths.Base); } catch (Exception e) { failure = e; }
            try { AutostartRegistration.ForCurrentProcess().Set(false); } catch (Exception e) { failure ??= e; }
            if (failure is not null) throw failure;
            NativeMethods.Alert(Messages.Unregistered, NativeMethods.MB_ICONINFORMATION);
            return 0;
        }

        using var mutex = new Mutex(false, SingleInstanceName);
        if (mode != "--check")
        {
            // Before touching files or the registry, so a second launch only focuses the window.
            bool owned;
            try { owned = mutex.WaitOne(0); } catch (AbandonedMutexException) { owned = true; }
            if (!owned)
            {
                BringExistingWindowToFront();
                return 0;
            }
        }

        try
        {
            paths.ImportLegacyPreferences();
            var runtimeLog = LoggerFactory.Create(b => b.AddSerilog(Log.Logger));
            var runtimeDir = ScrcpyRuntime.FromEmbedded(runtimeLog.CreateLogger<ScrcpyRuntime>()).EnsureExtracted(paths.Base);
            var adb = ScrcpyLocation.ResolveAdb(runtimeDir, Environment.GetEnvironmentVariable("ADB"), runtimeLog.CreateLogger("Startup"));
            var scrcpy = new ScrcpyLocation(runtimeDir, adb);

            if (mode == "--check")
            {
                ListCameras(scrcpy, runtimeLog);
                return 0;
            }

            var startup = new StartupContext(paths, scrcpy, StartHidden: mode == "--tray");
            Microsoft.UI.Xaml.Application.Start(p =>
            {
                var queue = DispatcherQueue.GetForCurrentThread();
                SynchronizationContext.SetSynchronizationContext(new Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(queue));
                _ = new App(startup);
            });
            return 0;
        }
        finally
        {
            if (mode != "--check")
            {
                try { mutex.ReleaseMutex(); } catch (ApplicationException) { }
            }
        }
    }

    /// <summary>Shows scrcpy's camera list in a message box: a GUI-subsystem executable has no console to print to.</summary>
    private static void ListCameras(ScrcpyLocation scrcpy, ILoggerFactory loggers)
    {
        var tools = new AdbClient(scrcpy, loggers.CreateLogger<AdbClient>());
        var listing = tools.ListAsync("--list-cameras", CancellationToken.None).GetAwaiter().GetResult();
        var text = listing.Text.Trim();
        if (listing.Error is not null) throw new CameraException(CameraError.Other, $"{listing.Error}\n\n{text}");
        if (text == "") text = Messages.CheckEmpty;
        NativeMethods.Alert(Messages.CheckTitle + "\n\n" + text, NativeMethods.MB_ICONINFORMATION);
    }

    private static void BringExistingWindowToFront()
    {
        var hwnd = NativeMethods.FindWindow(null, Messages.AppTitle);
        if (hwnd == 0) return;
        NativeMethods.ShowWindow(hwnd, NativeMethods.SW_SHOW);
        NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
        NativeMethods.SetForegroundWindow(hwnd);
    }
}

/// <summary>What startup resolved before the UI exists.</summary>
public sealed record StartupContext(AppPaths Paths, ScrcpyLocation Scrcpy, bool StartHidden);

internal static class LogSetup
{
    /// <summary>
    /// Structured log in %LOCALAPPDATA%\AndroidCamera: message templates keep the
    /// properties, which are appended as JSON. About 1 MB per file, two files kept.
    /// </summary>
    public static void Configure(AppPaths paths)
    {
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .WriteTo.File(
                paths.LogFile,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.ffffff} [{Level:u3}] {SourceContext}: {Message:lj} {Properties:j}{NewLine}{Exception}",
                rollOnFileSizeLimit: true,
                fileSizeLimitBytes: 1 << 20,
                retainedFileCountLimit: 2,
                shared: true)
            .CreateLogger();
    }
}
