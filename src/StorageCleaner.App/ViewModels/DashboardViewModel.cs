using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StorageCleaner.Core.Platform;
using StorageCleaner.Core.Scanning;
using StorageCleaner.Core.Util;

namespace StorageCleaner.App.ViewModels;

public sealed partial class DashboardViewModel : ObservableObject
{
    private const int TopCount = 10;
    private readonly ScanSessionViewModel _scan;

    public DashboardViewModel(ScanSessionViewModel scan)
    {
        _scan = scan;
        _scan.ScanFinished += (_, result) =>
        {
            LoadResult(result);
            RefreshDrives(); // free space may have changed
        };
        _scan.PropertyChanged += OnScanPropertyChanged;
        _scan.TreeChanged += (_, _) =>
        {
            if (_scan.LastResult is { } current) LoadResult(current);
            RefreshDrives();
        };
        ResultPath = ResultOnDisk = ResultFiles = ResultFolders = ResultDuration = ResultState = "";
        CoverageText = InaccessibleSummary = "";
        RefreshDrives();
        if (_scan.LastResult is { } last) LoadResult(last);
    }

    public ScanSessionViewModel Scan => _scan;
    public ObservableCollection<DriveCardViewModel> Drives { get; } = [];
    public ObservableCollection<ItemRowViewModel> LargestFiles { get; } = [];
    public ObservableCollection<ItemRowViewModel> LargestFolders { get; } = [];
    public ObservableCollection<string> InaccessiblePaths { get; } = [];

    public bool IsElevated => ElevationService.IsElevated;
    public bool IsNotElevated => !ElevationService.IsElevated;

    [ObservableProperty] public partial bool HasResult { get; set; }
    [ObservableProperty] public partial string ResultPath { get; set; }
    [ObservableProperty] public partial string ResultOnDisk { get; set; }
    [ObservableProperty] public partial string ResultFiles { get; set; }
    [ObservableProperty] public partial string ResultFolders { get; set; }
    [ObservableProperty] public partial string ResultDuration { get; set; }
    [ObservableProperty] public partial string ResultState { get; set; }
    [ObservableProperty] public partial bool ResultIncomplete { get; set; }
    [ObservableProperty] public partial string CoverageText { get; set; }
    [ObservableProperty] public partial bool HasInaccessible { get; set; }
    [ObservableProperty] public partial string InaccessibleSummary { get; set; }

    [RelayCommand]
    private void RefreshDrives()
    {
        Drives.Clear();
        foreach (var d in DriveService.GetDrives())
            Drives.Add(new DriveCardViewModel(d, _scan));
    }

    [RelayCommand(CanExecute = nameof(CanStartScan))]
    private async Task ScanFolderAsync()
    {
        var window = App.MainWindow;
        if (window is null) return;
        var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(window.AppWindow.Id);
        var picked = await picker.PickSingleFolderAsync();
        if (picked is null) return;
        await _scan.StartScanAsync(picked.Path);
    }

    [RelayCommand]
    private void RestartElevated()
    {
        if (ElevationService.TryRestartElevated())
            App.MainWindow?.Close();
    }

    private bool CanStartScan() => !_scan.IsScanning;

    private void OnScanPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ScanSessionViewModel.IsScanning)) return;
        ScanFolderCommand.NotifyCanExecuteChanged();
        foreach (var d in Drives) d.ScanCommand.NotifyCanExecuteChanged();
    }

    private void LoadResult(ScanResult r)
    {
        var root = r.Root;
        HasResult = true;
        ResultPath = r.RootPath;
        ResultOnDisk = ByteSize.Format(root.SizeOnDisk);
        ResultFiles = root.FileCount.ToString("N0");
        ResultFolders = root.FolderCount.ToString("N0");
        ResultDuration = r.Duration.TotalSeconds < 60 ? $"{r.Duration.TotalSeconds:0.0} s" : $"{r.Duration:m\\:ss} min";
        ResultIncomplete = !r.IsComplete;
        ResultState = (r.IsComplete ? $"Complete · {r.FileSystem}" : "Cancelled: partial results") +
                      $" · scanned {r.StartedUtc.ToLocalTime():g} ({ScanSessionViewModel.Ago(r.StartedUtc)})";

        // How much of the drive's used space the scan accounts for (only meaningful for a whole-drive scan).
        var drive = PathUtil.IsVolumeRoot(r.RootPath) ? DriveService.TryGet(r.RootPath) : null;
        if (drive is not null && drive.UsedBytes > 0)
        {
            double pct = Math.Min(100, 100.0 * root.SizeOnDisk / drive.UsedBytes);
            long rest = Math.Max(0, drive.UsedBytes - root.SizeOnDisk);
            CoverageText = $"Scanned files account for {ByteSize.Format(root.SizeOnDisk)} of the {ByteSize.Format(drive.UsedBytes)} " +
                           $"used on {drive.Letter} ({pct:0}%). The remaining {ByteSize.Format(rest)} is in folders that could not be read, " +
                           "NTFS metadata, the page/hibernation files' reserved space, shadow copies, or other system areas.";
        }
        else
        {
            CoverageText = "";
        }

        long unreadable = r.ErrorCount;
        HasInaccessible = unreadable > 0;
        InaccessibleSummary = unreadable == 0 ? "" :
            $"{unreadable:N0} folder{(unreadable == 1 ? "" : "s")} could not be read, so their contents are not included in any size shown here." +
            (ElevationService.IsElevated ? "" : " Restarting as administrator will include most of them.");
        InaccessiblePaths.Clear();
        foreach (var e in r.Errors.OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase).Take(200))
            InaccessiblePaths.Add($"{e.Path}  ({e.Message.TrimEnd('.')})");

        LargestFiles.Clear();
        long reference = Math.Max(1, root.SizeOnDisk);
        foreach (var f in TreeQueries.LargestFiles(root, TopCount))
            LargestFiles.Add(new ItemRowViewModel(f, reference));

        LargestFolders.Clear();
        foreach (var d in TreeQueries.LargestSubfolders(root, TopCount))
            LargestFolders.Add(new ItemRowViewModel(d, reference));
    }
}

public sealed partial class DriveCardViewModel : ObservableObject
{
    private readonly ScanSessionViewModel _scan;

    public DriveCardViewModel(DriveSnapshot drive, ScanSessionViewModel scan)
    {
        Drive = drive;
        _scan = scan;
    }

    public DriveSnapshot Drive { get; }
    public string Title => string.IsNullOrWhiteSpace(Drive.Label) ? $"Local Disk ({Drive.Letter})" : $"{Drive.Label} ({Drive.Letter})";
    public string Details => Drive.CloudProvider is { } cloud
        ? $"{cloud} virtual drive · files are online, not local"
        : $"{Drive.FileSystem} · {(Drive.Type == DriveType.Removable ? "Removable" : "Fixed")} drive";
    public bool IsCloud => Drive.CloudProvider is not null;
    public string? CloudNote => IsCloud
        ? "Cloud-synced drive: its files live online. A scan lists your cloud files (it can be slow) and doesn't measure local disk use."
        : null;
    public double UsedFraction => Drive.UsedFraction;
    public string UsedText => $"{ByteSize.Format(Drive.UsedBytes)} used";
    public string FreeText => $"{ByteSize.Format(Drive.FreeBytes)} free of {ByteSize.Format(Drive.TotalBytes)}";
    public string PercentText => $"{Drive.UsedFraction * 100:0}%";
    public bool IsLowOnSpace => Drive.UsedFraction >= 0.9;
    public string Glyph => IsCloud ? "" : Drive.Type == DriveType.Removable ? "" : "";

    [RelayCommand(CanExecute = nameof(CanScan))]
    private Task ScanAsync() => _scan.StartScanAsync(Drive.RootPath);

    private bool CanScan() => !_scan.IsScanning;
}

public sealed partial class ItemRowViewModel
{
    public ItemRowViewModel(FsNode node, long reference)
    {
        Node = node;
        Path = node.FullPath;
        Location = System.IO.Path.GetDirectoryName(Path) ?? "";
        SizeText = ByteSize.Format(node.SizeOnDisk);
        Share = (double)node.SizeOnDisk / reference;
        ShareText = Share >= 0.001 ? $"{Share * 100:0.0}%" : "<0.1%";
        Glyph = node.IsDirectory ? "" : "";
        Detail = node.IsDirectory
            ? $"{node.FileCount:N0} files · {Location}"
            : $"{node.LastWriteUtc.ToLocalTime():d} · {Location}";
    }

    public FsNode Node { get; }
    public string Name => Node.Name;
    public string Path { get; }
    public string Location { get; }
    public string Detail { get; }
    public string SizeText { get; }
    public double Share { get; }
    public string ShareText { get; }
    public string Glyph { get; }

    [RelayCommand]
    private void Reveal() => ElevationService.RevealInExplorer(Path);

    [RelayCommand]
    private void Explore() => App.MainWindow?.ShowInExplorer(Node);
}
