using System.ComponentModel;
using System.Runtime.InteropServices.WindowsRuntime;
using AndroidCamera.Core;
using AndroidCamera.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace AndroidCamera.App.Views;

public sealed partial class CameraPage : Page
{
    private WriteableBitmap? _bitmap;

    public CameraViewModel ViewModel { get; } = App.Services.GetRequiredService<CameraViewModel>();

    public CameraPage()
    {
        InitializeComponent();
        ViewModel.PropertyChanged += OnViewModelChanged;
        UpdatePreview();
    }

    /// <summary>Content is centred with a maximum width. (MaxWidth with Stretch inside a ScrollViewer mis-places the content in WinUI.)</summary>
    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e) => Body.Width = Math.Max(0, Math.Min(1040, e.NewSize.Width));

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CameraViewModel.Preview)) UpdatePreview();
    }

    /// <summary>Copies the reduced BGR frame into a bitmap that is reused while its size stays the same.</summary>
    private void UpdatePreview()
    {
        if (ViewModel.Preview is not { } t)
        {
            PreviewImage.Source = null;
            _bitmap = null;
            return;
        }
        if (_bitmap is null || _bitmap.PixelWidth != t.Width || _bitmap.PixelHeight != t.Height)
        {
            _bitmap = new WriteableBitmap(t.Width, t.Height);
            PreviewImage.Source = _bitmap;
        }
        using (var stream = _bitmap.PixelBuffer.AsStream())
        {
            var bgra = new byte[t.Width * t.Height * 4];
            t.CopyToBgra(bgra);
            stream.Write(bgra, 0, bgra.Length);
        }
        _bitmap.Invalidate();
    }

    /// <summary>The preview keeps the 16:9 shape of the virtual camera.</summary>
    private void OnPreviewSizeChanged(object sender, SizeChangedEventArgs e) => PreviewHost.Height = Math.Clamp(e.NewSize.Width * 9 / 16, 180, 400);

    public Visibility GoodVis(StreamState s) => Converters.Vis(s == StreamState.Streaming);
    public Visibility BadVis(StreamState s) => Converters.Vis(s == StreamState.Error);
    public Visibility WarnVis(StreamState s) => Converters.Vis(s is StreamState.Reconnecting or StreamState.Connecting);
    public Visibility NeutralVis(StreamState s) => Converters.Vis(s is StreamState.Stopped or StreamState.Idle);

    /// <summary>A filled dot when an application is using the camera, an empty circle otherwise.</summary>
    public string ConsumerGlyph(bool inUse) => inUse ? "" : "";
}
