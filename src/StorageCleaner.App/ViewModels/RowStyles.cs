using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using StorageCleaner.App.Controls;
using Windows.UI.Text;

namespace StorageCleaner.App.ViewModels;

/// <summary>x:Bind helper functions for row styling.</summary>
public static class RowStyles
{
    private static SolidColorBrush? _large;

    public static Brush SizeBrush(bool isLarge) => isLarge
        ? _large ??= new SolidColorBrush(CategoryPalette.LargeItem)
        : (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];

    public static FontWeight SizeWeight(bool isLarge) => isLarge ? FontWeights.SemiBold : FontWeights.Normal;
}
