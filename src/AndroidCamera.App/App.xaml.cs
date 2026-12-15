using Microsoft.UI.Xaml;
namespace AndroidCamera.App;
public partial class App : Application
{
    public App() { InitializeComponent(); }
    protected override void OnLaunched(LaunchActivatedEventArgs args) { var w = new Window { Title = "t" }; w.Activate(); }
}
