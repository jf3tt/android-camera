using Microsoft.UI.Xaml;

namespace AndroidCamera.App.Views;

/// <summary>Functions for x:Bind.</summary>
public static class Converters
{
    public static Visibility Vis(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    public static Visibility VisNot(bool value) => value ? Visibility.Collapsed : Visibility.Visible;
    public static Visibility VisText(string? value) => string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
    public static bool HasText(string? value) => !string.IsNullOrEmpty(value);
    public static bool Not(bool value) => !value;
}
