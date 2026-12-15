using AndroidCamera.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AndroidCamera.App.Views;

public sealed partial class SettingsPage : Page
{
    public SettingsViewModel ViewModel { get; } = App.Services.GetRequiredService<SettingsViewModel>();

    public IReadOnlyList<string> SourceLabels => SettingsViewModel.SourceLabels;
    public IReadOnlyList<string> DecoderLabels => SettingsViewModel.DecoderLabels;
    public IReadOnlyList<string> WhiteBalanceLabels => SettingsViewModel.WhiteBalanceLabels;
    public IReadOnlyList<string> FocusLabels => SettingsViewModel.FocusLabels;
    public IReadOnlyList<string> SizeLabels => SettingsViewModel.SizeLabels;

    public SettingsPage() => InitializeComponent();

    /// <summary>Content is centred with a maximum width. (MaxWidth with Stretch inside a ScrollViewer mis-places the content in WinUI.)</summary>
    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e) => Body.Width = Math.Max(0, Math.Min(840, e.NewSize.Width));
}
