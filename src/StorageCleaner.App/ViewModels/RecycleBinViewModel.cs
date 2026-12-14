using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StorageCleaner.Core.Deletion;
using StorageCleaner.Core.Util;

namespace StorageCleaner.App.ViewModels;

/// <summary>Recycle Bin size and emptying (after confirmation). Shared by the Dashboard and the Activity page.</summary>
public sealed partial class RecycleBinViewModel : ObservableObject
{
    private readonly DispatcherQueue _dispatcher;

    public RecycleBinViewModel(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        Summary = "Checking…";
        Refresh();
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(EmptyCommand))]
    public partial long Bytes { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(EmptyCommand))]
    public partial long Items { get; set; }

    [ObservableProperty] public partial string Summary { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(EmptyCommand))]
    public partial bool IsBusy { get; set; }

    public void Refresh()
    {
        _ = Task.Run(() =>
        {
            var info = RecycleBin.Query();
            _dispatcher.TryEnqueue(() =>
            {
                Bytes = info.Bytes;
                Items = info.Items;
                Summary = info.Items == 0
                    ? "The Recycle Bin is empty."
                    : $"{ByteSize.Format(info.Bytes)} in {info.Items:N0} item{(info.Items == 1 ? "" : "s")}. This space is freed when the Recycle Bin is emptied.";
            });
        });
    }

    private bool CanEmpty() => Items > 0 && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanEmpty))]
    private async Task EmptyAsync()
    {
        if (App.MainWindow?.Content?.XamlRoot is not { } root) return;
        var confirm = new ContentDialog
        {
            XamlRoot = root,
            Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
            Title = "Empty the Recycle Bin?",
            Content = $"This permanently deletes {Items:N0} item{(Items == 1 ? "" : "s")} ({ByteSize.Format(Bytes)}) from the Recycle Bin " +
                      "on all drives, including items deleted with other programs. This cannot be undone.",
            PrimaryButtonText = "Empty Recycle Bin",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        IsBusy = true;
        Summary = "Emptying…";
        var result = await Task.Run(RecycleBin.Empty);
        IsBusy = false;

        long freed = result.Before.Bytes - result.After.Bytes;
        AppServices.Activity.Append([new ActivityEntry
        {
            TimeUtc = DateTime.UtcNow,
            Operation = "EmptyRecycleBin",
            Path = "Recycle Bin (all drives)",
            Outcome = result.Succeeded ? "Deleted" : "PartiallyDeleted",
            BytesFreed = Math.Max(0, freed),
            Message = result.Message,
        }]);
        Refresh();
        AppServices.Dashboard.RefreshDrivesCommand.Execute(null);

        await new ContentDialog
        {
            XamlRoot = root,
            Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
            Title = result.Succeeded ? $"Freed {ByteSize.Format(Math.Max(0, freed))}" : "The Recycle Bin was not fully emptied",
            Content = result.Message + (result.FreeSpaceDelta > 0 ? $" Free space on fixed drives grew by {ByteSize.Format(result.FreeSpaceDelta)} (measured)." : ""),
            CloseButtonText = "Close",
        }.ShowAsync();
    }
}
