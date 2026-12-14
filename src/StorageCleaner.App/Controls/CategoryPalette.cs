using Microsoft.UI;
using Microsoft.UI.Xaml.Media;
using StorageCleaner.Core.Scanning;
using Windows.UI;

namespace StorageCleaner.App.Controls;

/// <summary>One colour per content category, shared by the Explorer, the treemap and legends. Tuned for the dark theme.</summary>
public static class CategoryPalette
{
    private static readonly Dictionary<FileCategory, Color> Colors = new()
    {
        [FileCategory.Folder] = Hex(0xE8B04A),
        [FileCategory.Video] = Hex(0xE8618C),
        [FileCategory.Image] = Hex(0x5BC07A),
        [FileCategory.Audio] = Hex(0xA98BF0),
        [FileCategory.Archive] = Hex(0xEE8A4E),
        [FileCategory.Document] = Hex(0x5AA9F0),
        [FileCategory.Code] = Hex(0x3CC6C4),
        [FileCategory.Program] = Hex(0x9FAFC4),
        [FileCategory.SystemTemp] = Hex(0x8C8C8C),
        [FileCategory.Other] = Hex(0xC7B9A1),
    };

    private static readonly Dictionary<FileCategory, SolidColorBrush> Brushes = [];

    /// <summary>Highlight colour for unusually large items.</summary>
    public static readonly Color LargeItem = Hex(0xFFB547);

    public static Color ColorOf(FileCategory c) => Colors[c];

    /// <summary>Brushes must be created on the UI thread; this caches one per category.</summary>
    public static SolidColorBrush BrushOf(FileCategory c)
    {
        if (!Brushes.TryGetValue(c, out var b))
            Brushes[c] = b = new SolidColorBrush(Colors[c]);
        return b;
    }

    private static Color Hex(uint rgb) =>
        ColorHelper.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
}
