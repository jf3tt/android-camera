using AndroidCamera.App.Views;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace AndroidCamera.App;

/// <summary>The window: Mica, a custom title bar and top navigation between the camera and its settings.</summary>
public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        Nav.SelectedItem = CameraItem;
        ContentFrame.Navigate(typeof(CameraPage), null, new SuppressNavigationTransitionInfo());
        Activated += (_, e) => TitleText.Opacity = e.WindowActivationState == WindowActivationState.Deactivated ? 0.6 : 1;
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var page = args.IsSettingsSelected ? typeof(SettingsPage) : typeof(CameraPage);
        if (ContentFrame.CurrentSourcePageType != page)
            ContentFrame.Navigate(page, null, new SuppressNavigationTransitionInfo());
    }

    public void ShowSettings() => Nav.SelectedItem = Nav.SettingsItem;
    public void ShowCamera() => Nav.SelectedItem = CameraItem;
}
