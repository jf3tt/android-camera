using AndroidCamera.Core.Updates;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace AndroidCamera.ViewModels;

public enum BannerKind { Info, Success, Warning, Error }

/// <summary>What the update view model needs from the rest of the application.</summary>
/// <param name="IsCameraInUse">Whether an application (Meet, Windows Camera…) reads the virtual camera right now.</param>
/// <param name="IsWindowVisible">Whether the window is shown; a hidden app restarts hidden after an update.</param>
/// <param name="TempRoot">Where download folders are created (%TEMP%).</param>
public sealed record UpdateHost(Func<bool> IsCameraInUse, Func<bool> IsWindowVisible, string TempRoot);

/// <summary>
/// Update checks and installation: the banner on the main window (Update now / Later / Skip this version, download progress)
/// and the Updates settings. Checks run a little after startup and then once a day; nothing is installed without the user's
/// consent unless "Install updates automatically" is on, and then only while no application uses the camera.
/// </summary>
public sealed partial class UpdateViewModel : ObservableObject
{
    public static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan CheckInterval = TimeSpan.FromDays(1);
    public static readonly TimeSpan Tick = TimeSpan.FromMinutes(10);

    private readonly UpdateChecker _checker;
    private readonly UpdateDownloader _downloader;
    private readonly IInstallerLauncher _launcher;
    private readonly IUpdateSettingsStore _store;
    private readonly UpdateEndpoints _endpoints;
    private readonly UpdateHost _host;
    private readonly TimeProvider _time;
    private readonly ILogger<UpdateViewModel> _log;
    private UpdateSettings _settings;
    private ReleaseInfo? _available;
    /// <summary>"Later" hides the banner for this version until the next start.</summary>
    private string _dismissed = "";
    private bool _confirmingInterrupt;
    private bool _loading;

    public UpdateViewModel(UpdateChecker checker, UpdateDownloader downloader, IInstallerLauncher launcher, IUpdateSettingsStore store,
        UpdateEndpoints endpoints, UpdateHost host, TimeProvider time, ILogger<UpdateViewModel> log)
    {
        _checker = checker;
        _downloader = downloader;
        _launcher = launcher;
        _store = store;
        _endpoints = endpoints;
        _host = host;
        _time = time;
        _log = log;
        _settings = store.Load();
        _loading = true;
        AutoCheck = _settings.AutoCheck;
        AutoInstall = _settings.AutoInstall;
        _loading = false;
        CurrentVersion = checker.Current.ToString() + (endpoints.IsTestServer ? " (update test server)" : "");
        ReleaseNotesUrl = NotesFor(null);
        StatusText = LastCheckText();
    }

    public UpdateSettings Settings => _settings;
    public ReleaseInfo? Available => _available;

    // ---- settings page ----

    [ObservableProperty] private bool _autoCheck;
    [ObservableProperty] private bool _autoInstall;
    [ObservableProperty] private string _currentVersion = "";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private bool _isChecking;
    /// <summary>The notes of the offered release, or of the installed version.</summary>
    [ObservableProperty] private Uri? _releaseNotesUrl;

    partial void OnAutoCheckChanged(bool value) { if (!_loading) Save(_settings with { AutoCheck = value }); }
    partial void OnAutoInstallChanged(bool value) { if (!_loading) Save(_settings with { AutoInstall = value }); }

    // ---- banner ----

    [ObservableProperty] private bool _showBanner;
    [ObservableProperty] private BannerKind _bannerKind;
    [ObservableProperty] private string _bannerTitle = "";
    [ObservableProperty] private string _bannerMessage = "";
    /// <summary>Update now / Later / Skip are offered.</summary>
    [ObservableProperty] private bool _showActions;
    [ObservableProperty] private string _updateLabel = "Update now";
    [ObservableProperty] private bool _isDownloading;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private bool _showNotesLink;

    /// <summary>Reports how the previous update went, removes old downloads and starts the daily checks.</summary>
    public void Start(CancellationToken stop)
    {
        ReportPendingUpdate();
        UpdateDownloader.DeleteLeftovers(_host.TempRoot, _log);
        _ = RunScheduleAsync(stop);
    }

    private void ReportPendingUpdate()
    {
        if (_settings.PendingTo.Length == 0) return;
        var to = _settings.PendingTo;
        if (SemVersion.TryParse(to, out var target) && _checker.Current >= target)
        {
            _log.LogInformation("Update: now running {Version} (was {Previous})", _checker.Current, _settings.PendingFrom);
            ShowMessage(BannerKind.Success, $"Updated to {_checker.Current}", "Android USB Camera was updated.", notes: true);
        }
        else
        {
            _log.LogWarning("Update: {Version} was not installed; still {Current}", to, _checker.Current);
            ShowMessage(BannerKind.Warning, "The update was not installed", $"Version {to} could not be installed. The setup log is in %TEMP% (Setup Log *.txt).", notes: false);
        }
        Save(_settings with { PendingFrom = "", PendingTo = "" });
    }

    private async Task RunScheduleAsync(CancellationToken stop)
    {
        try
        {
            await Task.Delay(StartupDelay, _time, stop);
            while (!stop.IsCancellationRequested)
            {
                await TickAsync(stop);
                await Task.Delay(Tick, _time, stop);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            _log.LogError(e, "Update schedule stopped");
        }
    }

    /// <summary>One scheduler step: a check when one is due, then an automatic install when allowed.</summary>
    internal async Task TickAsync(CancellationToken ct)
    {
        if (AutoCheck && IsCheckDue()) await CheckCoreAsync(manual: false, ct);
        if (AutoInstall && _available is { } r && !IsBusy && _settings.SkippedVersion != r.Version)
        {
            if (_host.IsCameraInUse())
                _log.LogInformation("Update: {Version} waits, the camera is in use", r.Version);
            else
                await InstallCoreAsync(r, automatic: true, ct);
        }
    }

    private bool IsCheckDue() =>
        _settings.LastCheck is not { } last || _time.GetUtcNow() - last >= CheckInterval || _time.GetUtcNow() < last;

    private bool IsBusy => IsChecking || IsDownloading;

    [RelayCommand]
    private Task CheckNowAsync() => CheckCoreAsync(manual: true, CancellationToken.None);

    private async Task CheckCoreAsync(bool manual, CancellationToken ct)
    {
        if (IsBusy) return;
        IsChecking = true;
        StatusText = "Checking for updates…";
        try
        {
            var (outcome, settings) = await _checker.CheckAsync(_settings, ct);
            Save(settings);
            _available = outcome.Status == CheckStatus.Available ? outcome.Release : _available;
            if (outcome.Status == CheckStatus.UpToDate) _available = null;
            ReleaseNotesUrl = NotesFor(_available);
            StatusText = outcome.Status switch
            {
                CheckStatus.Available => outcome.Message + (outcome.IsSkipped ? " (skipped)" : ""),
                CheckStatus.UpToDate => outcome.Message + " " + LastCheckText(),
                _ => manual ? outcome.Message : LastCheckText(),
            };
            if (outcome.Status == CheckStatus.Available && outcome.Release is { } r)
            {
                // A manual check offers even a skipped or postponed version again.
                if (manual || (!outcome.IsSkipped && _dismissed != r.Version)) Offer(r);
            }
            else if (manual && outcome.Status == CheckStatus.UpToDate && ShowActions)
            {
                ShowBanner = false;
            }
        }
        finally
        {
            IsChecking = false;
        }
    }

    private void Offer(ReleaseInfo r)
    {
        _confirmingInterrupt = false;
        UpdateLabel = "Update now";
        BannerKind = BannerKind.Info;
        BannerTitle = $"Version {r.Version} is available";
        BannerMessage = $"You have {_checker.Current}. Updating takes about a minute and asks for administrator permission.";
        ShowActions = true;
        ShowNotesLink = true;
        ShowBanner = true;
    }

    [RelayCommand]
    private Task UpdateNowAsync()
    {
        if (_available is not { } r || IsBusy) return Task.CompletedTask;
        if (_host.IsCameraInUse() && !_confirmingInterrupt)
        {
            // Setup restarts the app, which stops the virtual camera for a few seconds.
            _confirmingInterrupt = true;
            BannerKind = BannerKind.Warning;
            BannerMessage = "An application is using the camera right now. Updating will interrupt its video for a few seconds while the app restarts.";
            UpdateLabel = "Update anyway";
            return Task.CompletedTask;
        }
        return InstallCoreAsync(r, automatic: false, CancellationToken.None);
    }

    [RelayCommand]
    private void Later()
    {
        if (_available is { } r) _dismissed = r.Version;
        ShowBanner = false;
    }

    [RelayCommand]
    private void Skip()
    {
        if (_available is { } r)
        {
            Save(_settings with { SkippedVersion = r.Version });
            StatusText = $"Version {r.Version} is skipped. A newer one will be offered again.";
        }
        ShowBanner = false;
    }

    [RelayCommand]
    private void CloseBanner() => ShowBanner = false;

    private async Task InstallCoreAsync(ReleaseInfo release, bool automatic, CancellationToken ct)
    {
        IsDownloading = true;
        Progress = 0;
        ShowActions = false;
        ShowNotesLink = false;
        if (!automatic || _host.IsWindowVisible())
        {
            BannerKind = BannerKind.Info;
            BannerTitle = $"Downloading version {release.Version}…";
            BannerMessage = "";
            ShowBanner = true;
        }
        VerifiedInstaller? installer = null;
        try
        {
            var progress = new Progress<double>(f => Progress = Math.Round(f * 100));
            installer = await _downloader.DownloadAsync(release, _host.TempRoot, progress, ct);
            BannerTitle = $"Installing version {release.Version}…";
            BannerMessage = "Accept the administrator prompt. The app closes and starts again when the update is installed.";
            Save(_settings with { PendingFrom = _checker.Current.ToString(), PendingTo = release.Version });
            var code = await _launcher.RunAsync(installer, new InstallOptions(VerySilent: automatic, RestartInTray: !_host.IsWindowVisible()), ct);
            // Setup closes this app when it installs, so getting here means it stopped early (declined prompt, error).
            _log.LogWarning("Update: Setup ended with code {Code} without installing", code);
            Save(_settings with { PendingFrom = "", PendingTo = "" });
            Fail(automatic, $"Setup ended without installing (code {code}). If you declined the administrator prompt, try again.");
            if (automatic)
            {
                // A declined prompt must not come back every ten minutes: automatic installs stay off until turned on again.
                AutoInstall = false;
            }
        }
        catch (UpdateException e)
        {
            _log.LogWarning(e, "Update failed");
            Save(_settings with { PendingFrom = "", PendingTo = "" });
            Fail(automatic, e.Message);
        }
        catch (OperationCanceledException) { }
        finally
        {
            IsDownloading = false;
            if (installer is not null) UpdateDownloader.TryDeleteFolder(installer.Folder, _log);
        }
    }

    private void Fail(bool automatic, string message)
    {
        StatusText = message;
        if (automatic && !_host.IsWindowVisible()) return;
        ShowMessage(BannerKind.Error, "The update did not finish", message, notes: false);
        ShowActions = _available is not null;
        UpdateLabel = "Try again";
    }

    private void ShowMessage(BannerKind kind, string title, string message, bool notes)
    {
        BannerKind = kind;
        BannerTitle = title;
        BannerMessage = message;
        ShowActions = false;
        ShowNotesLink = notes;
        ShowBanner = true;
    }

    private Uri? NotesFor(ReleaseInfo? release)
    {
        var text = release?.NotesUrl ?? (_endpoints.IsTestServer ? _endpoints.ReleasesPage : $"{_endpoints.ReleasesPage}/tag/v{_checker.Current}");
        return Uri.TryCreate(text, UriKind.Absolute, out var u) && _endpoints.IsAllowedPage(u) ? u : null;
    }

    private string LastCheckText() => _settings.LastCheck is { } t
        ? $"Last checked {t.ToLocalTime():g}."
        : "Not checked yet.";

    private void Save(UpdateSettings settings)
    {
        _settings = settings;
        try { _store.Save(settings); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.LogWarning(e, "Update settings not saved"); }
    }
}
