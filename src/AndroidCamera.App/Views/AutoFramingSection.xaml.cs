using AndroidCamera.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;

namespace AndroidCamera.App.Views;

public sealed partial class AutoFramingSection : UserControl
{
    public AutoFramingViewModel Framing { get; } = App.Services.GetRequiredService<AutoFramingViewModel>();

    public AutoFramingSection() => InitializeComponent();
}
