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

    /// <summary>From this page width the controls panel sits next to the preview; below it slides over it.</summary>
    public const double InlinePaneMinWidth = 880;

    /// <summary>Whether the user wants the panel open in a wide window (remembered while the app runs).</summary>
    private bool _paneWanted = true;
    private bool _switchingMode;

    public CameraViewModel ViewModel { get; } = App.Services.GetRequiredService<CameraViewModel>();
    public PictureViewModel Picture { get; } = App.Services.GetRequiredService<PictureViewModel>();
    public StreamViewModel Stream { get; } = App.Services.GetRequiredService<StreamViewModel>();

    public IReadOnlyList<string> SourceLabels => StreamViewModel.SourceLabels;
    public IReadOnlyList<string> SizeLabels => StreamViewModel.SizeLabels;
    public IReadOnlyList<string> FpsLabels => StreamViewModel.FpsLabels;

    public CameraPage()
    {
        InitializeComponent();
        ViewModel.PropertyChanged += OnViewModelChanged;
        Split.RegisterPropertyChangedCallback(SplitView.IsPaneOpenProperty, (_, _) =>
        {
            if (!_switchingMode && Split.DisplayMode == SplitViewDisplayMode.Inline) _paneWanted = Split.IsPaneOpen;
        });
        UpdatePreview();
    }

    /// <summary>
    /// A wide window shows the controls panel beside the preview (open unless the user hid it);
    /// a narrow one keeps the preview full width and opens the panel over it on demand.
    /// </summary>
    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var inline = e.NewSize.Width >= InlinePaneMinWidth;
        var mode = inline ? SplitViewDisplayMode.Inline : SplitViewDisplayMode.Overlay;
        if (Split.DisplayMode == mode && e.PreviousSize.Width > 0) return;
        _switchingMode = true;
        try
        {
            Split.DisplayMode = mode;
            Split.IsPaneOpen = inline && _paneWanted;
            // An overlay is a transient surface (Acrylic); beside the content the panel is a layer on Mica.
            Split.PaneBackground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[inline ? "LayerFillColorDefaultBrush" : "AcrylicInAppFillColorDefaultBrush"];
        }
        finally
        {
            _switchingMode = false;
        }
    }

    private void OnClosePane(object sender, RoutedEventArgs e)
    {
        Split.IsPaneOpen = false;
        PaneToggle.Focus(FocusState.Programmatic);
    }

    /// <summary>Content is centred with a maximum width. (MaxWidth with Stretch inside a ScrollViewer mis-places the content in WinUI.)</summary>
    private void OnMainSizeChanged(object sender, SizeChangedEventArgs e) => Body.Width = Math.Max(0, Math.Min(1040, e.NewSize.Width));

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
