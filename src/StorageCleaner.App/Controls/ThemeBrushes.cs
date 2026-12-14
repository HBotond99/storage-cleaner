using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace StorageCleaner.App;

/// <summary>Looks up a theme brush from code, with a neutral fallback instead of an exception.</summary>
public static class ThemeBrushes
{
    private static readonly SolidColorBrush Fallback = new(Colors.Gray);

    public static Brush Get(string key) =>
        Application.Current.Resources.TryGetValue(key, out var value) && value is Brush b ? b : Fallback;
}
