using Microsoft.UI.Xaml.Controls;
using StorageCleaner.App.ViewModels;

namespace StorageCleaner.App.Views;

public sealed partial class DashboardPage : Page
{
    public DashboardPage()
    {
        InitializeComponent();
    }

    public DashboardViewModel ViewModel { get; } = AppServices.Dashboard;
    public StorageCleaner.App.ViewModels.RecycleBinViewModel RecycleBin { get; } = AppServices.RecycleBin;
    public RecoverableViewModel Recoverable { get; } = AppServices.Recoverable;

    protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        Recoverable.Refresh();
    }

    private void ViewTreemap_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (AppServices.Scan.LastResult is { } r) App.MainWindow?.ShowInTreemap(r.Root);
    }
}
