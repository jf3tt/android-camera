using AndroidCamera.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;

namespace AndroidCamera.App.Views;

public sealed partial class BackgroundSection : UserControl
{
    public PictureViewModel Picture { get; } = App.Services.GetRequiredService<PictureViewModel>();

    public BackgroundSection() => InitializeComponent();
}
