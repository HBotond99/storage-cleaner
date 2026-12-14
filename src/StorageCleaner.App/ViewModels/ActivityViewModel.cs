using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using StorageCleaner.Core.Deletion;
using StorageCleaner.Core.Platform;
using StorageCleaner.Core.Util;

namespace StorageCleaner.App.ViewModels;

/// <summary>The Activity page: every deletion attempt with its real outcome, newest first.</summary>
public sealed partial class ActivityViewModel : ObservableObject
{
    public ActivityViewModel()
    {
        Entries = [];
        Totals = "";
    }

    [ObservableProperty] public partial List<ActivityRowViewModel> Entries { get; set; }
    [ObservableProperty] public partial string Totals { get; set; }
    [ObservableProperty] public partial bool IsEmpty { get; set; }

    public RecycleBinViewModel RecycleBin => AppServices.RecycleBin;
    public string LogFile => AppServices.Activity.File;

    [RelayCommand]
    public void Reload()
    {
        var list = AppServices.Activity.ReadRecent();
        Entries = list.Select(e => new ActivityRowViewModel(e)).ToList();
        IsEmpty = Entries.Count == 0;
        long freed = list.Sum(e => e.BytesFreed);
        long recycled = list.Sum(e => e.BytesRecycled);
        int problems = list.Count(e => !ActivityRowViewModel.IsSuccess(e.Outcome));
        Totals = list.Count == 0 ? "" :
            $"{list.Count:N0} entries · {ByteSize.Format(freed)} freed · {ByteSize.Format(recycled)} moved to the Recycle Bin · {problems:N0} with problems";
        RecycleBin.Refresh();
    }

    [RelayCommand]
    private void OpenLogFolder() => ElevationService.RevealInExplorer(LogFile);
}

public sealed class ActivityRowViewModel
{
    public ActivityRowViewModel(ActivityEntry e)
    {
        Entry = e;
        bool ok = IsSuccess(e.Outcome);
        bool pending = e.Outcome is "PendingReboot" or "Skipped" or "NotRecycled" or "Cancelled" or "NotInstalled" or "StoppedWaiting" or "StillInstalled";
        Glyph = ok ? "" : pending ? "" : "";
        Brush = ThemeBrushes.Get(ok ? "SystemFillColorSuccessBrush" : pending ? "SystemFillColorCautionBrush" : "SystemFillColorCriticalBrush");
    }

    public static bool IsSuccess(string outcome) => outcome is "Deleted" or "Recycled" or "Uninstalled" or "UninstalledRestartNeeded";

    public ActivityEntry Entry { get; }
    public string Glyph { get; }
    public Brush Brush { get; }
    public string Time => Entry.TimeUtc.ToLocalTime().ToString("g");
    public string Path => Entry.Path;
    public string Operation => Entry.Operation switch
    {
        "Recycle" => "Recycle Bin",
        "Delete" => "Permanent delete",
        "DeleteAtRestart" => "Delete at restart",
        "EmptyRecycleBin" => "Empty Recycle Bin",
        "Uninstall" => "Uninstall",
        var other => other,
    };
    public string Outcome => Entry.Outcome switch
    {
        "PartiallyDeleted" => "Partly deleted",
        "PendingReboot" => "Pending restart",
        "NotRecycled" => "Not moved",
        "UninstalledRestartNeeded" => "Uninstalled (restart)",
        "StillInstalled" => "Still installed",
        "StoppedWaiting" => "Stopped waiting",
        "NotInstalled" => "Already gone",
        var other => other,
    };
    public string SizeText => Entry.BytesFreed > 0 ? $"{ByteSize.Format(Entry.BytesFreed)} freed"
        : Entry.BytesRecycled > 0 ? $"{ByteSize.Format(Entry.BytesRecycled)} to bin" : "";
    public string Message => Entry.Message;
}
