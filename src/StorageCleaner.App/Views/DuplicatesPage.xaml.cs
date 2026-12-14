using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using StorageCleaner.App.ViewModels;

namespace StorageCleaner.App.Views;

public sealed partial class DuplicatesPage : Page
{
    public DuplicatesPage()
    {
        InitializeComponent();
    }

    public DuplicatesViewModel ViewModel { get; } = AppServices.Duplicates;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.RefreshScopes(); // the Explorer's current folder may have changed
    }

    private void GoToDashboard_Click(object sender, RoutedEventArgs e) => App.MainWindow?.ShowDashboard();
}
