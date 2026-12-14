using Microsoft.UI.Dispatching;
using StorageCleaner.App.ViewModels;
using StorageCleaner.Core.Deletion;
using StorageCleaner.Core.Duplicates;
using StorageCleaner.Core.Settings;
using StorageCleaner.Core.Safety;

namespace StorageCleaner.App;

/// <summary>Process-wide singletons. Created once on the UI thread by <see cref="MainWindow"/>.</summary>
public static class AppServices
{
    private static ScanSessionViewModel? _scan;
    private static DashboardViewModel? _dashboard;
    private static ExplorerViewModel? _explorer;
    private static RecycleBinViewModel? _recycleBin;
    private static ActivityViewModel? _activityPage;
    private static TreemapViewModel? _treemap;
    private static DuplicatesViewModel? _duplicates;
    private static AppsViewModel? _apps;
    private static RecoverableViewModel? _recoverable;
    private static SettingsViewModel? _settingsPage;

    public static SafetyPolicy Safety { get; } = SafetyPolicy.CreateDefault();
    public static ActivityLog Activity { get; } = new();
    public static HashCache Hashes { get; } = new(HashCache.DefaultPath);
    public static AppSettings Settings { get; private set; } = new();
    /// <summary>Set when settings.json could not be read at start (defaults are in use).</summary>
    public static string? SettingsLoadError { get; private set; }

    public static ScanSessionViewModel Scan => _scan ?? throw new InvalidOperationException("AppServices not initialized.");
    public static DashboardViewModel Dashboard => _dashboard ??= new DashboardViewModel(Scan);
    public static ExplorerViewModel Explorer => _explorer ??= new ExplorerViewModel(Scan);
    public static RecycleBinViewModel RecycleBin => _recycleBin ?? throw new InvalidOperationException("AppServices not initialized.");
    public static ActivityViewModel ActivityPage => _activityPage ??= new ActivityViewModel();
    public static TreemapViewModel Treemap => _treemap ??= new TreemapViewModel(Scan);
    public static DuplicatesViewModel Duplicates => _duplicates ??= new DuplicatesViewModel(Scan);
    /// <summary>The Duplicates page's state if it was ever opened (no search otherwise).</summary>
    public static DuplicatesViewModel? DuplicatesIfCreated => _duplicates;
    public static RecoverableViewModel Recoverable => _recoverable ?? throw new InvalidOperationException("AppServices not initialized.");
    public static SettingsViewModel SettingsPage => _settingsPage ??= new SettingsViewModel();
    public static AppsViewModel Apps => _apps ?? throw new InvalidOperationException("AppServices not initialized.");

    public static void Initialize(DispatcherQueue dispatcher)
    {
        _scan ??= new ScanSessionViewModel(dispatcher);
        _recycleBin ??= new RecycleBinViewModel(dispatcher);
        _apps ??= new AppsViewModel(dispatcher);
        _recoverable ??= new RecoverableViewModel(dispatcher);
    }

    /// <summary>Reads settings.json and applies it (protected folders go to the safety policy).</summary>
    public static void LoadSettings()
    {
        (Settings, SettingsLoadError) = AppSettings.Load();
        Safety.SetUserProtectedFolders(Settings.ProtectedFolders);
    }

    /// <summary>Saves and applies the settings. Returns an error message if they could not be written.</summary>
    public static string? SaveSettings()
    {
        Safety.SetUserProtectedFolders(Settings.ProtectedFolders);
        try { Settings.Save(); return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return $"Settings could not be saved: {ex.Message}"; }
    }
}
