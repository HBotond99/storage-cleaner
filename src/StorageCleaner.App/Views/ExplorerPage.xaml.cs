using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using StorageCleaner.App.ViewModels;
using Windows.System;

namespace StorageCleaner.App.Views;

public sealed partial class ExplorerPage : Page
{
    public ExplorerPage()
    {
        InitializeComponent();
    }

    public ExplorerViewModel ViewModel { get; } = AppServices.Explorer;
    public DashboardViewModel Dashboard { get; } = AppServices.Dashboard;

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => ViewModel.SetSelection(List.SelectedItems.OfType<ExplorerRowViewModel>());

    private void List_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is ExplorerRowViewModel row)
            ViewModel.Open(row);
    }

    private void List_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Enter when List.SelectedItems.Count == 1 && List.SelectedItem is ExplorerRowViewModel row:
                ViewModel.Open(row);
                e.Handled = true;
                break;
            case VirtualKey.Delete when List.SelectedItems.Count > 0:
                ViewModel.DeleteSelectedCommand.Execute(null);
                e.Handled = true;
                break;
            case VirtualKey.Back:
                ViewModel.GoUpCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    private void Breadcrumb_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Item is Crumb crumb) ViewModel.NavigateTo(crumb.Node);
    }

    private void GoToDashboard_Click(object sender, RoutedEventArgs e) => App.MainWindow?.ShowDashboard();
}
