using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using StorageCleaner.App.Controls;
using StorageCleaner.App.ViewModels;
using Windows.System;

namespace StorageCleaner.App.Views;

public sealed partial class TreemapPage : Page
{
    public TreemapPage()
    {
        InitializeComponent();
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TreemapViewModel.Result)) Map.Result = ViewModel.Result;
        };
        ViewModel.SelectionChanged += (_, _) => Map.Selected = ViewModel.Selected.ToList();
        Map.Result = ViewModel.Result;
        Map.Selected = ViewModel.Selected.ToList();
    }

    public TreemapViewModel ViewModel { get; } = AppServices.Treemap;

    private void MapHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Inside the 1 px border.
        ViewModel.SetSize(Math.Max(0, e.NewSize.Width - 2), Math.Max(0, e.NewSize.Height - 2));
    }

    private void Map_HoverChanged(object? sender, TileEventArgs e) => ViewModel.SetHover(e.Tile);

    private void Map_TileClicked(object? sender, TileEventArgs e)
    {
        Map.Focus(FocusState.Pointer);
        ViewModel.Click(e.Tile, e.Control);
    }

    private void Map_TileDoubleClicked(object? sender, TileEventArgs e) => ViewModel.DoubleClick(e.Tile);

    private void Map_TileRightClicked(object? sender, TileEventArgs e)
    {
        ViewModel.SelectForMenu(e.Tile);
        // Only open the menu over a tile that can be acted on.
        if (ViewModel.HasSelection)
            TileMenu.ShowAt(Map, new FlyoutShowOptions { Position = e.Position });
    }

    private void Map_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Back:
                ViewModel.GoUpCommand.Execute(null);
                break;
            case VirtualKey.Enter:
                ViewModel.ZoomIntoSelectedCommand.Execute(null);
                break;
            case VirtualKey.Delete when ViewModel.HasSelection:
                ViewModel.DeleteSelectedCommand.Execute(null);
                break;
            case VirtualKey.Escape:
                ViewModel.ClearSelectionCommand.Execute(null);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void Breadcrumb_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Item is Crumb crumb) ViewModel.NavigateTo(crumb.Node);
    }

    private void GoToDashboard_Click(object sender, RoutedEventArgs e) => App.MainWindow?.ShowDashboard();
}
