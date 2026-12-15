using AndroidCamera.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;

namespace AndroidCamera.App.Views;

/// <summary>The "Updates" group of the settings page.</summary>
public sealed partial class UpdateSettingsSection : UserControl
{
    public UpdateViewModel ViewModel { get; } = App.Services.GetRequiredService<UpdateViewModel>();

    public UpdateSettingsSection() => InitializeComponent();
}
