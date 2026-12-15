using AndroidCamera.Core;
using AndroidCamera.ViewModels;
using CommunityToolkit.Mvvm.Input;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinRT.Interop;

namespace AndroidCamera.App;

/// <summary>
/// Owns the window, the notification-area icon and the application's lifetime:
/// closing the window hides it to the tray when asked to, "Exit" really quits.
/// </summary>
public sealed class ShellService(CameraSession session, AndroidCamera.Infrastructure.AutostartRegistration autostart, ILogger<ShellService> log)
{
    private MainWindow? _window;
    private TaskbarIcon? _tray;
    private MenuFlyoutItem? _toggleItem;
    private ToggleMenuFlyoutItem? _mirrorItem;
    private ToggleMenuFlyoutItem? _autostartItem;
    private bool _exiting;
    private bool _shownOnce;
    private bool _hintShown;
    private volatile bool _visible;

    public bool IsVisible => _visible;

    /// <summary>Creates the window (shown unless started in the tray), the tray icon and starts streaming.</summary>
    public void Start(bool startHidden)
    {
        _window = new MainWindow();
        _window.AppWindow.Closing += OnClosing;
        _window.AppWindow.Changed += (_, _) => UpdateVisible();
        _window.Closed += (_, _) => _visible = false;

        session.IsWindowVisible = () => _visible;
        session.StreamLost += error => Dispatch(() => { if (!_visible) Notify(Messages.TrayLost, error.Message, warning: true); });
        session.PhoneBecameHot += info => Dispatch(() => Notify(info.Model, string.Format(Messages.TrayHotFormat, info.TempC), warning: true));
        session.Updated += OnMonitorUpdated;

        CreateTray();
        if (startHidden)
        {
            _visible = false;
        }
        else
        {
            ShowWindow();
        }
        session.Begin();
    }

    private void Dispatch(Action action) => _window?.DispatcherQueue.TryEnqueue(() => action());

    private void UpdateVisible()
    {
        if (_window is null) return;
        var minimized = _window.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        _visible = _window.AppWindow.IsVisible && !minimized;
    }

    public void ShowWindow()
    {
        if (_window is null) return;
        // The first show goes through Activate alone: AppWindow.Show() before the first activation can leave the content unrendered.
        if (_shownOnce) _window.AppWindow.Show();
        if (_window.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
        _window.Activate();
        ApplyInitialSize();
        _shownOnce = true;
        UpdateVisible();
        _visible = true;
    }

    private bool _sized;

    /// <summary>
    /// 1120×735 with a 650 px minimum, scaled for the monitor's DPI and centred on its work area.
    /// </summary>
    private void ApplyInitialSize()
    {
        if (_sized || _window is null) return;
        _sized = true;
        var hwnd = WindowNative.GetWindowHandle(_window);
        var dpi = NativeMethods.GetDpiForWindow(hwnd);
        var scale = dpi == 0 ? 1.0 : dpi / 96.0;
        var work = DisplayArea.GetFromWindowId(_window.AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var width = Math.Min((int)(1120 * scale), work.Width);
        var height = Math.Min((int)(735 * scale), work.Height);
        _window.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(
            work.X + (work.Width - width) / 2, work.Y + (work.Height - height) / 2, width, height));
        if (_window.AppWindow.Presenter is OverlappedPresenter presenter) presenter.PreferredMinimumWidth = (int)(650 * scale);
    }

    public void HideWindow()
    {
        _window?.AppWindow.Hide();
        _visible = false;
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_exiting) return;
        args.Cancel = true;
        if (!session.Current.CloseToTray || _tray is null)
        {
            // Quit the same way as the tray's Exit, so the stream stops and the phone is cleaned up before the process ends.
            Exit();
            return;
        }
        HideWindow();
        if (!_hintShown)
        {
            _hintShown = true;
            Notify(Messages.AppTitle, Messages.TrayHidden, warning: false);
        }
    }

    /// <summary>Quits for real: stops streaming, removes the icon and ends the message loop.</summary>
    public async void Exit()
    {
        if (_exiting) return;
        _exiting = true;
        try
        {
            HideWindow(); // stopping the stream can take a few seconds
            _tray?.Dispose();
            _tray = null;
            await session.DisposeAsync();
        }
        catch (Exception e)
        {
            log.LogError(e, "Shutdown failed");
        }
        finally
        {
            _window?.Close();
            Application.Current.Exit();
        }
    }

    // ---- notification area ----

    private void CreateTray()
    {
        try
        {
            var menu = new MenuFlyout();
            // H.NotifyIcon's native popup menu runs the item's Command (not its Click event).
            var show = new MenuFlyoutItem { Text = Messages.TrayShow, Command = new RelayCommand(ShowWindow) };
            _toggleItem = new MenuFlyoutItem { Text = Messages.TrayStart, Command = new RelayCommand(session.Toggle) };
            _mirrorItem = new ToggleMenuFlyoutItem
            {
                Text = Messages.TrayMirror,
                Command = new RelayCommand(() => _ = UpdateAsync(p => p with { Mirror = !p.Mirror })),
            };
            _autostartItem = new ToggleMenuFlyoutItem
            {
                Text = Messages.TrayAutostart,
                Command = new RelayCommand(() => _ = UpdateAsync(p => p with { Autostart = !autostart.IsEnabled() })),
            };
            var exit = new MenuFlyoutItem { Text = Messages.TrayExit, Command = new RelayCommand(Exit) };
            foreach (var item in new MenuFlyoutItemBase[] { show, _toggleItem, _mirrorItem, _autostartItem, new MenuFlyoutSeparator(), exit })
                menu.Items.Add(item);

            _tray = new TaskbarIcon
            {
                ToolTipText = Messages.AppTitle,
                ContextMenuMode = ContextMenuMode.PopupMenu,
                ContextFlyout = menu,
                NoLeftClickDelay = true,
                IconSource = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"))),
                LeftClickCommand = new RelayCommand(ShowWindow),
            };
            _tray.ForceCreate();
            RefreshMenu();
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Tray icon unavailable"); // the window still works without it
            _tray = null;
        }
    }

    /// <summary>Changes one setting on top of the current ones, so a concurrent edit in the settings page is not undone.</summary>
    private async Task UpdateAsync(Func<Preferences, Preferences> change)
    {
        try { await session.UpdateAsync(change); }
        catch (Exception e) { log.LogWarning(e, "Tray: settings change failed"); }
    }

    private void RefreshMenu()
    {
        if (_toggleItem is null) return;
        _toggleItem.Text = session.IsLive ? Messages.TrayStop : Messages.TrayStart;
        _mirrorItem!.IsChecked = session.Current.Mirror;
        _autostartItem!.IsChecked = session.Current.Autostart;
    }

    private string _tip = "";

    private void OnMonitorUpdated(MonitorState state)
    {
        RefreshMenu();
        if (_tray is null) return;
        var tip = Messages.AppTitle + "\n" + state.Status;
        if (tip == _tip) return;
        _tip = tip;
        _tray.ToolTipText = tip.Length > 127 ? tip[..127] : tip;
    }

    private void Notify(string title, string text, bool warning)
    {
        try { _tray?.ShowNotification(title, text, warning ? NotificationIcon.Warning : NotificationIcon.Info); }
        catch (Exception e) { log.LogDebug(e, "Notification failed"); }
    }
}
