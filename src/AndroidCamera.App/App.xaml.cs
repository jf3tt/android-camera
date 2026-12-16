using AndroidCamera.Core;
using AndroidCamera.Core.Abstractions;
using AndroidCamera.Core.Video;
using AndroidCamera.Infrastructure.MediaFoundation;
using AndroidCamera.Infrastructure;
using AndroidCamera.Infrastructure.Android;
using AndroidCamera.Infrastructure.Decoding;
using AndroidCamera.Infrastructure.Sinks;
using AndroidCamera.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Serilog;

namespace AndroidCamera.App;

public partial class App : Microsoft.UI.Xaml.Application
{
    private readonly StartupContext _startup;
    private ServiceProvider? _services;
    private ShellService? _shell;

    public App(StartupContext startup)
    {
        _startup = startup;
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            if (e.Exception is { } ex)
            {
                if (string.IsNullOrEmpty(ex.StackTrace))
                    Log.Fatal(ex, "Unhandled UI exception: {Message}{NewLine}{StackTrace}", e.Message, Environment.NewLine, Environment.StackTrace);
                else
                    Log.Fatal(ex, "Unhandled UI exception: {Message}", e.Message);
            }
            else
            {
                Log.Fatal("Unhandled UI exception: {Message}{NewLine}{StackTrace}", e.Message, Environment.NewLine, Environment.StackTrace);
            }
            e.Handled = true;
        };
    }

    public static IServiceProvider Services => ((App)Current)._services!;

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _services = BuildServices(_startup, DispatcherQueue.GetForCurrentThread());
        _shell = _services.GetRequiredService<ShellService>();
        _shell.Start(_startup.StartHidden);
        UpdateServices.Start(_services, _shell, DispatcherQueue.GetForCurrentThread());
    }

    private static ServiceProvider BuildServices(StartupContext s, DispatcherQueue queue)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddSerilog(Log.Logger, dispose: false));
        services.AddSingleton(s);
        services.AddSingleton(s.Paths);
        services.AddSingleton(s.Scrcpy);

        // Infrastructure
        services.AddSingleton<ICredentialProtector, DpapiCredentialProtector>();
        services.AddSingleton<IPreferencesStore>(sp => new JsonPreferencesStore(s.Paths.Preferences, sp.GetRequiredService<ICredentialProtector>(), sp.GetRequiredService<ILogger<JsonPreferencesStore>>()));
        services.AddSingleton(_ => AutostartRegistration.ForCurrentProcess());
        services.AddSingleton<IPreferencesPersistence, PreferencesPersistence>();
        services.AddSingleton(sp => new FFmpegLocator(s.Scrcpy.Directory));
        services.AddSingleton<FFmpegDecoder>();
        services.AddSingleton<MediaFoundationDecoder>();
        services.AddSingleton<IProbeableDecoder>(sp => sp.GetRequiredService<MediaFoundationDecoder>());
        // Android: Media Foundation or ffmpeg per the setting; iPhone: always ffmpeg.
        services.AddSingleton(sp => new AdaptiveVideoDecoder(sp.GetRequiredService<IProbeableDecoder>(), sp.GetRequiredService<FFmpegDecoder>(), sp.GetRequiredService<ILogger<AdaptiveVideoDecoder>>()));
        services.AddSingleton<IVideoDecoder>(sp => sp.GetRequiredService<AdaptiveVideoDecoder>());
        services.AddSingleton<IDecoderNotices>(sp => sp.GetRequiredService<AdaptiveVideoDecoder>());
        services.AddSingleton<AdbClient>();
        services.AddSingleton<IAndroidTools>(sp => sp.GetRequiredService<AdbClient>());
        services.AddSingleton<AndroidSource>();
        services.AddSingleton(sp => new IPhoneSource(sp.GetRequiredService<FFmpegDecoder>(), sp.GetRequiredService<ILoggerFactory>()));
        // A still image instead of the phone, only when ANDROIDCAMERA_DEMO_IMAGE is set (screenshots, demos).
        var demoImage = Environment.GetEnvironmentVariable(DemoFrameSource.Variable);
        if (string.IsNullOrWhiteSpace(demoImage))
            services.AddSingleton<IFrameSource, DeviceSource>();
        else
        {
            Log.Warning("Demo mode: streaming the image {Image} instead of the phone", demoImage);
            services.AddSingleton<IFrameSource>(new DemoFrameSource(Path.GetFullPath(demoImage)));
        }
        services.AddSingleton<IFrameSinkFactory>(_ => new WindowsCameraSinkFactory(() => FilterRegistration.FromEmbedded().Install(s.Paths.Base)));

        // Core
        services.AddSingleton(CameraTiming.Default);
        services.AddSingleton(sp =>
        {
            var prefs = sp.GetRequiredService<IPreferencesStore>().Load();
            prefs = prefs with { Autostart = sp.GetRequiredService<AutostartRegistration>().IsEnabled() }; // the registry is the source of truth
            var camera = new CameraController(sp.GetRequiredService<IFrameSource>(), sp.GetRequiredService<IFrameSinkFactory>(),
                sp.GetRequiredService<IPreferencesPersistence>(), sp.GetRequiredService<CameraTiming>(), prefs, sp.GetRequiredService<ILogger<CameraController>>(),
                () => new SelfieSegmenter(sp.GetRequiredService<ILogger<SelfieSegmenter>>()));
            camera.CreateFaceDetector = () => new FaceDetector();
            return camera;
        });
        services.AddSingleton(sp =>
        {
            var camera = sp.GetRequiredService<CameraController>();
            return new PhoneMonitor(sp.GetRequiredService<IAndroidTools>(), () => camera.Current.Source == Sources.Android, sp.GetRequiredService<ILogger<PhoneMonitor>>());
        });
        services.AddSingleton<MonitorService>();

        // UI
        services.AddSingleton<IUiDispatcher>(new DispatcherQueueAdapter(queue));
        services.AddSingleton<CameraSession>();
        services.AddSingleton<CameraViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<PictureViewModel>();
        services.AddSingleton<AutoFramingViewModel>();
        services.AddSingleton<StreamViewModel>();
        services.AddSingleton<ShellService>();
        services.AddUpdates(s);
        return services.BuildServiceProvider();
    }
}

internal sealed class DispatcherQueueAdapter(DispatcherQueue queue) : IUiDispatcher
{
    public void Post(Action action) => queue.TryEnqueue(() => action());
}
