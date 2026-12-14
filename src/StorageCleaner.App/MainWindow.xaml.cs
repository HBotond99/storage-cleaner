using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StorageCleaner.App.ViewModels;
using StorageCleaner.App.Views;
using StorageCleaner.Core.Platform;
using Windows.Graphics;

namespace StorageCleaner.App;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        AppServices.LoadSettings();
        AppServices.Initialize(DispatcherQueue.GetForCurrentThread());
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredTheme = Microsoft.UI.Windowing.TitleBarTheme.Dark;
        AppWindow.Resize(new SizeInt32(1440, 960));
        string icon = System.IO.Path.Join(AppContext.BaseDirectory, "Assets", "StorageCleaner.ico");
        AppWindow.SetIcon(icon); // taskbar and Alt+Tab
        TitleIcon.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(icon)) { DecodePixelWidth = 32 };
        ElevationBadge.Text = ElevationService.IsElevated ? "Â· Administrator" : "";

        // Create the shared view models now so they all observe the cached scan when it loads.
        _ = AppServices.Dashboard;
        _ = AppServices.Explorer;
        _ = AppServices.Treemap;
        // List (and measure) installed apps at start so their folders get the "uninstall instead" caution everywhere
        // and the Dashboard can show the largest ones by measured size.
        _ = AppServices.Apps.LoadAsync(measure: true);
        // The built-in settings item is labelled in the Windows display language; the rest of the app is English.
        Nav.Loaded += (_, _) => { if (Nav.SettingsItem is NavigationViewItem s) { s.Content = "Settings"; Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(s, "Settings"); } };
        Nav.SelectedItem = DashboardItem;
        _ = AppServices.Scan.LoadCachedAsync();
    }

    public void ShowDashboard() => Nav.SelectedItem = DashboardItem;

    /// <summary>Selects a page by its navigation tag ("Apps", "Duplicates", â€¦; "Settings" for the settings page).</summary>
    public void ShowPage(string tag)
    {
        if (tag == "Settings") { Nav.SelectedItem = Nav.SettingsItem; return; }
        Nav.SelectedItem = Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (string)i.Tag == tag);
    }

    /// <summary>Opens the Explorer at a node (folder: inside it; file: its folder).</summary>
    public void ShowInExplorer(StorageCleaner.Core.Scanning.FsNode node)
    {
        AppServices.Explorer.NavigateTo(node);
        Nav.SelectedItem = ExplorerItem;
    }

    /// <summary>Opens the treemap at a node (folder: zoomed into it; file: its folder, with the file selected).</summary>
    public void ShowInTreemap(StorageCleaner.Core.Scanning.FsNode node)
    {
        AppServices.Treemap.NavigateTo(node);
        Nav.SelectedItem = TreemapItem;
    }

    public ScanSessionViewModel Scan => AppServices.Scan;

    public Visibility ShowDoneIcon(bool isScanning, bool isError) =>
        !isScanning && !isError ? Visibility.Visible : Visibility.Collapsed;

    public Visibility Not(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var tag = args.IsSettingsSelected ? "Settings" : (args.SelectedItem as NavigationViewItem)?.Tag as string;
        var page = tag switch
        {
            "Dashboard" => typeof(DashboardPage),
            "Explorer" => typeof(ExplorerPage),
            "Treemap" => typeof(TreemapPage),
            "Duplicates" => typeof(DuplicatesPage),
            "Apps" => typeof(AppsPage),
            "Activity" => typeof(ActivityPage),
            "Settings" => typeof(SettingsPage),
            _ => null,
        };
        if (page != null && ContentFrame.CurrentSourcePageType != page)
            ContentFrame.Navigate(page);
    }
}
