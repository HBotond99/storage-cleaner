using System.Text.Json;
using System.Text.Json.Serialization;
using StorageCleaner.Core.Deletion;
using StorageCleaner.Core.Util;

namespace StorageCleaner.Core.Settings;

/// <summary>User preferences, stored as JSON in <c>%LOCALAPPDATA%\StorageCleaner\settings.json</c>.</summary>
public sealed class AppSettings
{
    public const long DefaultLargeItemBytes = 1L << 30;

    public static string DefaultPath { get; } = Path.Join(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StorageCleaner", "settings.json");

    /// <summary>Which option the delete dialog starts on. The user still chooses (and confirms) every time.</summary>
    public DeletionMode DefaultDeletionMode { get; set; } = DeletionMode.RecycleBin;

    /// <summary>Items at least this large are highlighted in the Explorer.</summary>
    public long LargeItemBytes { get; set; } = DefaultLargeItemBytes;

    /// <summary>Items (of at least 100 MB) taking at least this share of their folder are highlighted too.</summary>
    public double LargeItemShare { get; set; } = 0.10;

    /// <summary>Folders the user protected: never deleted by this app, and copies there are always kept.</summary>
    public List<string> ProtectedFolders { get; set; } = [];

    /// <summary>Temp items modified more recently than this are not offered for cleanup (they may be in use).</summary>
    public int TempMinAgeDays { get; set; } = 2;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Loads the settings. A missing file gives defaults; an unreadable one gives defaults and an error message.</summary>
    public static (AppSettings Settings, string? Error) Load(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            if (!File.Exists(path)) return (new AppSettings(), null);
            var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Json) ?? new AppSettings();
            s.Sanitize();
            return (s, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return (new AppSettings(), $"Settings could not be read ({ex.Message}); defaults are used. Saving will replace the file.");
        }
    }

    /// <summary>Writes the settings atomically (temp file, then replace).</summary>
    public void Save(string? path = null)
    {
        path ??= DefaultPath;
        Sanitize();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Clamps values into sensible ranges and normalizes the folder list.</summary>
    public void Sanitize()
    {
        if (!Enum.IsDefined(DefaultDeletionMode)) DefaultDeletionMode = DeletionMode.RecycleBin;
        LargeItemBytes = Math.Clamp(LargeItemBytes, 1L << 20, 1L << 40);
        if (double.IsNaN(LargeItemShare)) LargeItemShare = 0.10;
        LargeItemShare = Math.Clamp(LargeItemShare, 0.01, 1.0);
        TempMinAgeDays = Math.Clamp(TempMinAgeDays, 0, 365);
        var folders = new List<string>();
        foreach (var f in ProtectedFolders ?? [])
        {
            if (string.IsNullOrWhiteSpace(f)) continue;
            string n;
            try { n = PathUtil.Normalize(f); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (!folders.Contains(n, StringComparer.OrdinalIgnoreCase)) folders.Add(n);
        }
        ProtectedFolders = folders;
    }
}
