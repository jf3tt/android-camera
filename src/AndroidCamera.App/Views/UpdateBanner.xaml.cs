using AndroidCamera.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;

namespace AndroidCamera.App.Views;

/// <summary>The update banner of the main window (<see cref="UpdateViewModel"/>).</summary>
public sealed partial class UpdateBanner : UserControl
{
    public UpdateViewModel ViewModel { get; } = App.Services.GetRequiredService<UpdateViewModel>();

    public UpdateBanner() => InitializeComponent();

    public static InfoBarSeverity ToSeverity(BannerKind kind) => kind switch
    {
        BannerKind.Success => InfoBarSeverity.Success,
        BannerKind.Warning => InfoBarSeverity.Warning,
        BannerKind.Error => InfoBarSeverity.Error,
        _ => InfoBarSeverity.Informational,
    };
}
