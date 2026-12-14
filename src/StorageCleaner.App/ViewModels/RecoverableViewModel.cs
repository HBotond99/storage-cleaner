using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using StorageCleaner.Core.Apps;
using StorageCleaner.Core.Cleanup;
using StorageCleaner.Core.Platform;
using StorageCleaner.Core.Util;

namespace StorageCleaner.App.ViewModels;

/// <summary>
/// The Dashboard's "Potentially recoverable" panel: itemised places where space could be freed, each with the action
/// that frees it. Nothing here deletes anything by itself; every action goes through its own confirmation.
/// </summary>
public sealed partial class RecoverableViewModel : ObservableObject
{
    private readonly DispatcherQueue _dispatcher;
    private TempReport? _temp;
    private bool _analyzingTemp;

    public RecoverableViewModel(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        TempText = "Checking…";
        DuplicatesText = AppsText = TotalText = "";
        AppServices.RecycleBin.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(RecycleBinViewModel.Bytes)) UpdateTotal(); };
        AppServices.Apps.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(AppsViewModel.Rows) or nameof(AppsViewModel.IsMeasuring)) UpdateApps(); };
    }

    public RecycleBinViewModel RecycleBin => AppServices.RecycleBin;

    [ObservableProperty] public partial string TempText { get; set; }
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(CleanTempCommand))] public partial bool HasOldTemp { get; set; }
    [ObservableProperty] public partial string DuplicatesText { get; set; }
    [ObservableProperty] public partial string DuplicatesButtonText { get; set; } = "Find duplicates";
    [ObservableProperty] public partial string AppsText { get; set; }
    [ObservableProperty] public partial List<AppRowViewModel> TopApps { get; set; } = [];
    [ObservableProperty] public partial string TotalText { get; set; }

    /// <summary>Re-checks everything (called when the Dashboard is shown).</summary>
    public void Refresh()
    {
        RecycleBin.Refresh();
        UpdateDuplicates();
        UpdateApps();
        _ = AnalyzeTempAsync();
    }

    private async Task AnalyzeTempAsync()
    {
        if (_analyzingTemp) return;
        _analyzingTemp = true;
        try
        {
            string folder = AppServices.Safety.Locations.UserTemp;
            int days = AppServices.Settings.TempMinAgeDays;
            _temp = await Task.Run(() => TempCleanup.Analyze(folder, days, DateTime.UtcNow));
            var t = _temp;
            TempText = $"{ByteSize.Format(t.TotalBytes)} in {t.Folder}. "
                + (t.OldItems.Count == 0 ? "Nothing in it is old enough to offer for cleanup"
                    : $"{ByteSize.Format(t.OldBytes)} in {t.OldItems.Count:N0} item{(t.OldItems.Count == 1 ? "" : "s")} not changed for {Days(t.MinAgeDays)}")
                + (t.RecentCount > 0 ? $"; {ByteSize.Format(t.RecentBytes)} is newer and may be in use, so it is left alone." : ".")
                + (t.UnreadableCount > 0 ? $" {t.UnreadableCount:N0} folder(s) inside could not be read." : "");
            HasOldTemp = t.OldItems.Count > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _temp = null;
            HasOldTemp = false;
            TempText = $"The temp folder could not be measured: {ex.Message}";
        }
        finally { _analyzingTemp = false; }
        UpdateTotal();
    }

    private static string Days(int d) => d == 1 ? "a day" : $"{d} days";

    [RelayCommand(CanExecute = nameof(HasOldTemp))]
    private async Task CleanTempAsync()
    {
        if (_temp is null) return;
        var candidates = TempCleanup.Candidates(_temp, AppServices.Scan.LastResult?.Root);
        await Views.DeleteDialog.ShowForCandidatesAsync(candidates);
        await AnalyzeTempAsync();
    }

    [RelayCommand]
    private void ShowTemp() => ElevationService.RevealInExplorer(AppServices.Safety.Locations.UserTemp.TrimEnd('\\'));

    internal void UpdateDuplicates()
    {
        var d = AppServices.DuplicatesIfCreated;
        if (d is null || !d.HasResult)
        {
            DuplicatesText = "Not searched yet. The Duplicates page finds identical files in the scan; you choose which copy to keep.";
            DuplicatesButtonText = "Find duplicates";
        }
        else
        {
            long bytes = d.Groups.Sum(g => g.Group.RecoverableBytes);
            DuplicatesText = d.Groups.Count == 0 ? "The last search found no duplicates."
                : $"Up to {ByteSize.Format(bytes)} in redundant copies ({d.Groups.Count:N0} groups) found by the last search. At least one copy of each is always kept.";
            DuplicatesButtonText = "Review duplicates";
        }
        UpdateTotal();
    }

    private void UpdateApps()
    {
        var rows = AppServices.Apps.AllRows.Where(r => r.App.Class is AppClass.Application && r.App.Size > 0)
            .OrderByDescending(r => r.App.Size).Take(5).ToList();
        TopApps = rows;
        AppsText = rows.Count == 0 ? "Installed apps are being listed…"
            : "The largest installed apps. Uninstall the ones you no longer use (sizes marked “reported” come from the publisher).";
    }

    private void UpdateTotal()
    {
        long total = RecycleBin.Bytes + (_temp?.OldBytes ?? 0);
        var d = AppServices.DuplicatesIfCreated;
        if (d is { HasResult: true }) total += d.Groups.Sum(g => g.Group.RecoverableBytes);
        TotalText = total > 0 ? $"Up to {ByteSize.Format(total)} could be freed from the items below. Nothing has been freed yet." : "";
    }

    [RelayCommand]
    private void OpenDuplicates() => App.MainWindow?.ShowPage("Duplicates");

    [RelayCommand]
    private void OpenApps() => App.MainWindow?.ShowPage("Apps");

    [RelayCommand]
    private async Task OpenStorageSettingsAsync() =>
        await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:storagesense"));
}
