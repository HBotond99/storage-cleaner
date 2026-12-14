using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using StorageCleaner.App.ViewModels;

namespace StorageCleaner.App.Views;

public sealed partial class SettingsPage : Page
{
    private bool _ready;

    public SettingsPage()
    {
        InitializeComponent();
        ModeChoice.SelectedIndex = ViewModel.PermanentByDefault ? 1 : 0;
        _ready = true;
    }

    public SettingsViewModel ViewModel { get; } = AppServices.SettingsPage;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.RefreshCacheInfo();
    }

    private void ModeChoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ready) ViewModel.PermanentByDefault = ModeChoice.SelectedIndex == 1;
    }

    private void RemoveProtected_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string path) ViewModel.RemoveProtectedFolderCommand.Execute(path);
    }
}
