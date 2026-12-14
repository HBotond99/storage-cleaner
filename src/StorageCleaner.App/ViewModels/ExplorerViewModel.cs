using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using StorageCleaner.App.Controls;
using StorageCleaner.Core.Platform;
using StorageCleaner.Core.Scanning;
using StorageCleaner.Core.Util;
using Windows.ApplicationModel.DataTransfer;

namespace StorageCleaner.App.ViewModels;

public enum SortColumn { Name, Size, Type, Modified }

public sealed record Crumb(string Label, FsNode Node)
{
    public override string ToString() => Label;
}

/// <summary>
/// The Explorer: browse the scan tree folder by folder (largest first) or search the current folder's subtree.
/// </summary>
public sealed partial class ExplorerViewModel : ObservableObject
{
    public const int MaxSearchResults = 5000;

    private static readonly (string Label, long Bytes)[] SizeOptionsData =
    [
        ("Any size", 0), ("At least 1 MB", 1L << 20), ("At least 10 MB", 10L << 20), ("At least 100 MB", 100L << 20),
        ("At least 1 GB", 1L << 30), ("At least 10 GB", 10L << 30),
    ];

    private static readonly (string Label, int Days)[] ModifiedOptionsData =
    [
        ("Any time", 0), ("Not modified in 1 month", 30), ("Not modified in 6 months", 182),
        ("Not modified in 1 year", 365), ("Not modified in 3 years", 3 * 365),
    ];

    private readonly ScanSessionViewModel _scan;
    private readonly Stack<FsNode> _back = new();
    private readonly DispatcherQueueTimer _debounce;
    private CancellationTokenSource? _searchCts;
    private List<FsNode> _currentItems = [];
    private List<FsNode> _selected = [];

    public ExplorerViewModel(ScanSessionViewModel scan)
    {
        _scan = scan;
        _debounce = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _debounce.Interval = TimeSpan.FromMilliseconds(250);
        _debounce.IsRepeating = false;
        _debounce.Tick += (_, _) => Rebuild();

        SearchText = LocationText = SummaryText = FolderNotice = SelectionText = EmptyText = "";
        Rows = [];
        SortBy = SortColumn.Size;
        SortDescending = true;

        _scan.ScanFinished += (_, r) =>
        {
            _back.Clear();
            ShowFolder(r.Root, remember: false);
        };
        _scan.TreeChanged += (_, _) => OnTreeChanged();
        _scan.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ScanSessionViewModel.IsScanning)) RefreshFolderCommand.NotifyCanExecuteChanged();
        };
        if (_scan.LastResult is { } last) ShowFolder(last.Root, remember: false);
    }

    public IReadOnlyList<string> CategoryOptions { get; } =
        ["All types", .. FileCategories.All.Select(FileCategories.DisplayName)];
    public IReadOnlyList<string> SizeOptions { get; } = SizeOptionsData.Select(o => o.Label).ToList();
    public IReadOnlyList<string> ModifiedOptions { get; } = ModifiedOptionsData.Select(o => o.Label).ToList();
    public ObservableCollection<Crumb> Crumbs { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasScan), nameof(NoScan))]
    [NotifyCanExecuteChangedFor(nameof(GoUpCommand), nameof(RefreshFolderCommand))]
    public partial FsNode? CurrentFolder { get; set; }

    [ObservableProperty] public partial List<ExplorerRowViewModel> Rows { get; set; }
    [ObservableProperty] public partial string SearchText { get; set; }
    [ObservableProperty] public partial string LocationText { get; set; }
    [ObservableProperty] public partial int CategoryIndex { get; set; }
    [ObservableProperty] public partial int SizeIndex { get; set; }
    [ObservableProperty] public partial int ModifiedIndex { get; set; }
    [ObservableProperty] public partial bool IsSearchMode { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string SummaryText { get; set; }
    [ObservableProperty] public partial string FolderNotice { get; set; }
    [ObservableProperty] public partial bool HasFolderNotice { get; set; }
    [ObservableProperty] public partial bool IsEmpty { get; set; }
    [ObservableProperty] public partial string EmptyText { get; set; }
    [ObservableProperty] public partial string SelectionText { get; set; }
    [ObservableProperty] public partial bool HasSelection { get; set; }
    [ObservableProperty] public partial bool HasSingleSelection { get; set; }
    [ObservableProperty] public partial bool HasSingleFolderSelection { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NameSortGlyph), nameof(SizeSortGlyph), nameof(TypeSortGlyph), nameof(ModifiedSortGlyph))]
    public partial SortColumn SortBy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NameSortGlyph), nameof(SizeSortGlyph), nameof(TypeSortGlyph), nameof(ModifiedSortGlyph))]
    public partial bool SortDescending { get; set; }

    public bool HasScan => CurrentFolder is not null;
    public bool NoScan => CurrentFolder is null;
    public bool CanGoBack => _back.Count > 0;

    public string NameSortGlyph => Glyph(SortColumn.Name);
    public string SizeSortGlyph => Glyph(SortColumn.Size);
    public string TypeSortGlyph => Glyph(SortColumn.Type);
    public string ModifiedSortGlyph => Glyph(SortColumn.Modified);
    private string Glyph(SortColumn c) => SortBy != c ? "" : SortDescending ? "" : "";

    partial void OnSearchTextChanged(string value) => ScheduleRebuild();
    partial void OnLocationTextChanged(string value) => ScheduleRebuild();
    partial void OnCategoryIndexChanged(int value) => ScheduleRebuild();
    partial void OnSizeIndexChanged(int value) => ScheduleRebuild();
    partial void OnModifiedIndexChanged(int value) => ScheduleRebuild();

    private void ScheduleRebuild()
    {
        _debounce.Stop();
        _debounce.Start();
    }

    // ---- Navigation -------------------------------------------------------------------------

    /// <summary>Shows <paramref name="node"/> (a folder), or the folder containing it (a file).</summary>
    public void NavigateTo(FsNode node)
    {
        var folder = node.IsDirectory ? node : node.Parent;
        if (folder is not null) ShowFolder(folder, remember: true);
    }

    private void ShowFolder(FsNode folder, bool remember)
    {
        if (remember && CurrentFolder is not null && !ReferenceEquals(CurrentFolder, folder))
            _back.Push(CurrentFolder);
        CurrentFolder = folder;
        OnPropertyChanged(nameof(CanGoBack));
        GoBackCommand.NotifyCanExecuteChanged();

        Crumbs.Clear();
        var chain = new List<FsNode>();
        for (var n = folder; n != null; n = n.Parent) chain.Add(n);
        chain.Reverse();
        foreach (var n in chain) Crumbs.Add(new Crumb(n.Parent is null ? n.Name.TrimEnd('\\') : n.Name, n));

        FolderNotice = NoticeFor(folder);
        HasFolderNotice = FolderNotice.Length > 0;
        Rebuild();
    }

    [RelayCommand(CanExecute = nameof(CanGoUp))]
    private void GoUp()
    {
        if (CurrentFolder?.Parent is { } parent) ShowFolder(parent, remember: true);
    }

    private bool CanGoUp() => CurrentFolder?.Parent is not null;

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void GoBack()
    {
        while (_back.Count > 0)
        {
            var target = _back.Pop();
            if (IsAttached(target))
            {
                ShowFolder(target, remember: false);
                return;
            }
        }
        OnPropertyChanged(nameof(CanGoBack));
        GoBackCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Folder: open it here. File: show it in File Explorer.</summary>
    public void Open(ExplorerRowViewModel row)
    {
        if (row.Node.IsDirectory) ShowFolder(row.Node, remember: true);
        else ElevationService.RevealInExplorer(row.Path);
    }

    [RelayCommand]
    private void ShowInTreemap()
    {
        if (CurrentFolder is { } f) App.MainWindow?.ShowInTreemap(f);
    }

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task RefreshFolderAsync()
    {
        if (CurrentFolder is { } folder) await _scan.RefreshFolderAsync(folder);
    }

    private bool CanRefresh() => CurrentFolder is not null && !_scan.IsScanning;

    // ---- Filters & sorting -------------------------------------------------------------------

    [RelayCommand]
    private void ClearFilters()
    {
        SearchText = "";
        LocationText = "";
        CategoryIndex = 0;
        SizeIndex = 0;
        ModifiedIndex = 0;
    }

    [RelayCommand]
    private void Sort(string column)
    {
        var col = Enum.Parse<SortColumn>(column);
        if (SortBy == col) SortDescending = !SortDescending;
        else
        {
            SortBy = col;
            SortDescending = col is SortColumn.Size or SortColumn.Modified;
        }
        ApplyRows(_currentItems);
    }

    private SearchCriteria BuildCriteria()
    {
        int days = ModifiedOptionsData[Math.Clamp(ModifiedIndex, 0, ModifiedOptionsData.Length - 1)].Days;
        return new SearchCriteria
        {
            Name = SearchText,
            Location = LocationText,
            Category = CategoryIndex > 0 ? FileCategories.All[CategoryIndex - 1] : null,
            MinSize = SizeOptionsData[Math.Clamp(SizeIndex, 0, SizeOptionsData.Length - 1)].Bytes,
            ModifiedBefore = days > 0 ? DateTime.UtcNow.AddDays(-days) : null,
        };
    }

    private async void Rebuild()
    {
        _debounce.Stop();
        _searchCts?.Cancel();
        var folder = CurrentFolder;
        if (folder is null)
        {
            Rows = [];
            _currentItems = [];
            return;
        }

        var criteria = BuildCriteria();
        IsSearchMode = !criteria.IsEmpty;
        if (!IsSearchMode)
        {
            _currentItems = [.. folder.Children];
            bool unknown = folder.Has(NodeFlags.AccessDenied) || folder.Has(NodeFlags.Incomplete) || folder.Has(NodeFlags.Error);
            SummaryText = unknown
                ? "Contents unknown"
                : $"{Count(folder.Children.Length, "item")} · {ByteSize.Format(folder.SizeOnDisk)} on disk · " +
                  $"{Count(folder.FileCount, "file")} in {Count(folder.FolderCount, "folder")} below";
            EmptyText = unknown ? "" : "This folder is empty.";
            ApplyRows(_currentItems);
            return;
        }

        EmptyText = "Nothing matches these filters.";
        var cts = _searchCts = new CancellationTokenSource();
        IsBusy = true;
        try
        {
            var results = await Task.Run(() => TreeSearch.Find(folder, criteria, MaxSearchResults, cts.Token), cts.Token);
            if (cts.IsCancellationRequested) return;
            _currentItems = [.. results.Items];
            SummaryText = $"{results.MatchCount:N0} matches in {folder.FullPath}" +
                          (results.Truncated ? $" (largest {MaxSearchResults:N0} shown)" : "") +
                          $" · {ByteSize.Format(results.MatchingFileBytes)} in matching files";
            ApplyRows(_currentItems);
        }
        catch (OperationCanceledException)
        {
            // superseded by a newer search
        }
        finally
        {
            if (ReferenceEquals(cts, _searchCts)) IsBusy = false;
        }
    }

    private static string Count(long n, string noun) => n == 1 ? $"1 {noun}" : $"{n:N0} {noun}s";

    private void ApplyRows(List<FsNode> items)
    {
        IEnumerable<FsNode> sorted = SortBy switch
        {
            SortColumn.Name => SortDescending
                ? items.OrderByDescending(n => n.Name, StringComparer.CurrentCultureIgnoreCase)
                : items.OrderBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase),
            SortColumn.Type => SortDescending
                ? items.OrderByDescending(n => n.IsDirectory).ThenByDescending(n => ShellFileTypes.TypeNameFor(n.Name, n.IsDirectory), StringComparer.CurrentCultureIgnoreCase)
                : items.OrderByDescending(n => n.IsDirectory).ThenBy(n => ShellFileTypes.TypeNameFor(n.Name, n.IsDirectory), StringComparer.CurrentCultureIgnoreCase),
            SortColumn.Modified => SortDescending
                ? items.OrderByDescending(n => n.LastWriteFileTime)
                : items.OrderBy(n => n.LastWriteFileTime),
            _ => SortDescending
                ? items.OrderByDescending(n => n.SizeOnDisk).ThenByDescending(n => n.Size)
                : items.OrderBy(n => n.SizeOnDisk).ThenBy(n => n.Size),
        };

        long reference = Math.Max(1, CurrentFolder?.SizeOnDisk ?? 1);
        bool showLocation = IsSearchMode;
        Rows = sorted.Select(n => new ExplorerRowViewModel(n, reference, showLocation, this)).ToList();
        IsEmpty = Rows.Count == 0;
        SetSelection([]);
    }

    // ---- Selection ---------------------------------------------------------------------------

    public void SetSelection(IEnumerable<ExplorerRowViewModel> rows)
    {
        _selected = rows.Select(r => r.Node).ToList();
        HasSelection = _selected.Count > 0;
        HasSingleSelection = _selected.Count == 1;
        HasSingleFolderSelection = HasSingleSelection && _selected[0].IsDirectory;
        if (!HasSelection)
        {
            SelectionText = "";
            return;
        }
        // In search results a folder and something inside it can both be selected: count such space once.
        var set = new HashSet<FsNode>(_selected, ReferenceEqualityComparer.Instance);
        long total = _selected.Where(n => !HasSelectedAncestor(n, set)).Sum(n => n.Has(NodeFlags.HardLinkDuplicate) ? 0 : n.SizeOnDisk);
        SelectionText = $"{_selected.Count:N0} selected · {ByteSize.Format(total)} on disk";
    }

    private static bool HasSelectedAncestor(FsNode n, HashSet<FsNode> set)
    {
        for (var p = n.Parent; p != null; p = p.Parent)
            if (set.Contains(p)) return true;
        return false;
    }

    [RelayCommand]
    private void RevealSelected()
    {
        if (_selected.Count == 1) ElevationService.RevealInExplorer(_selected[0].FullPath);
    }

    [RelayCommand]
    private void OpenSelectedFolder()
    {
        if (_selected is [{ IsDirectory: true } folder]) ShowFolder(folder, remember: true);
    }

    /// <summary>Delete the selection (after confirmation in the delete dialog).</summary>
    [RelayCommand]
    private Task DeleteSelectedAsync() => Views.DeleteDialog.ShowForAsync(_selected.ToList());

    /// <summary>From a row's menu: the whole selection if the row is part of it, otherwise just that row.</summary>
    public Task DeleteFromRowAsync(ExplorerRowViewModel row) =>
        Views.DeleteDialog.ShowForAsync(_selected.Contains(row.Node) ? _selected.ToList() : [row.Node]);

    [RelayCommand]
    private void CopySelectedPaths() => CopyPaths(_selected.Select(n => n.FullPath));

    public static void CopyPaths(IEnumerable<string> paths)
    {
        var package = new DataPackage();
        package.SetText(string.Join(Environment.NewLine, paths));
        Clipboard.SetContent(package);
    }

    // ---- Tree changes ------------------------------------------------------------------------

    private void OnTreeChanged()
    {
        var folder = CurrentFolder;
        if (folder is null) return;
        // If the folder shown was removed, fall back to the nearest ancestor still in the tree.
        while (!IsAttached(folder) && folder.Parent is not null) folder = folder.Parent;
        ShowFolder(IsAttached(folder) ? folder : _scan.LastResult!.Root, remember: false);
    }

    private bool IsAttached(FsNode node)
    {
        var root = _scan.LastResult?.Root;
        var n = node;
        while (n.Parent is not null)
        {
            if (!n.Parent.Children.Contains(n)) return false;
            n = n.Parent;
        }
        return ReferenceEquals(n, root);
    }

    private static string NoticeFor(FsNode folder)
    {
        if (folder.Has(NodeFlags.AccessDenied))
            return "This folder could not be read (access denied), so its size is unknown. Restart as administrator to include it.";
        if (folder.Has(NodeFlags.LinkNotFollowed))
            return "This is a junction or symbolic link to another location. Links are never followed: the data is counted where it actually lives.";
        if (folder.Has(NodeFlags.Incomplete))
            return "This folder was not scanned because the scan was cancelled. Use Refresh to scan it.";
        if (folder.Has(NodeFlags.CloudPlaceholder) && folder.Children.Length == 0)
            return "Cloud folder whose contents are online only. It uses no local space.";
        if (folder.Has(NodeFlags.Error))
            return "This folder could not be read.";
        return "";
    }
}

/// <summary>One row of the Explorer list.</summary>
public sealed partial class ExplorerRowViewModel
{
    private const long LargeRelativeMin = 100L << 20; // items of 100 MB or more that also take a large share of their folder

    private readonly ExplorerViewModel _owner;

    public ExplorerRowViewModel(FsNode node, long reference, bool showLocation, ExplorerViewModel owner)
    {
        _owner = owner;
        Node = node;
        Category = FileCategories.Of(node);
        Share = (double)node.SizeOnDisk / reference;
        var settings = AppServices.Settings; // thresholds from Settings
        IsLarge = node.SizeOnDisk >= settings.LargeItemBytes
                  || (node.SizeOnDisk >= Math.Min(LargeRelativeMin, settings.LargeItemBytes) && Share >= settings.LargeItemShare);
        string location = showLocation ? (node.Parent?.FullPath ?? "") : "";
        SecondLine = showLocation
            ? location
            : node.IsDirectory && node.FileCount > 0 ? $"{node.FileCount:N0} files" + (node.FolderCount > 0 ? $" · {node.FolderCount:N0} folders" : "") : "";
        Badge = BadgeFor(node);
    }

    public FsNode Node { get; }
    public FileCategory Category { get; }
    public string Name => Node.Name;
    public string Path => Node.FullPath;
    public string SecondLine { get; }
    public bool HasSecondLine => SecondLine.Length > 0;
    public string Badge { get; }
    public bool HasBadge => Badge.Length > 0;
    public double Share { get; }
    public bool IsLarge { get; }
    public Visibility LargeMarker => IsLarge ? Visibility.Visible : Visibility.Collapsed;

    public string Glyph => Node.IsDirectory
        ? Node.Has(NodeFlags.LinkNotFollowed) ? "" : ""
        : Category switch
        {
            FileCategory.Video => "",
            FileCategory.Image => "",
            FileCategory.Audio => "",
            FileCategory.Archive => "",
            FileCategory.Document => "",
            FileCategory.Code => "",
            FileCategory.Program => "",
            FileCategory.SystemTemp => "",
            _ => "",
        };

    public SolidColorBrush CategoryBrush => CategoryPalette.BrushOf(Category);
    public string SizeText => Node.Has(NodeFlags.AccessDenied) || Node.Has(NodeFlags.Incomplete) ? "?" : ByteSize.Format(Node.SizeOnDisk);
    public string ShareText => Share >= 0.001 ? $"{Share * 100:0.0}%" : Share > 0 ? "<0.1%" : "";
    public string TypeText => ShellFileTypes.TypeNameFor(Node.Name, Node.IsDirectory);
    public string ModifiedText => Node.LastWriteFileTime > 0 ? Node.LastWriteUtc.ToLocalTime().ToString("g") : "";
    public string Tooltip => $"{Path}\nSize on disk: {ByteSize.Format(Node.SizeOnDisk)} · Size: {ByteSize.Format(Node.Size)}";

    private static string BadgeFor(FsNode n)
    {
        if (n.Has(NodeFlags.AccessDenied)) return "Unreadable";
        if (n.Has(NodeFlags.LinkNotFollowed)) return "Link · not followed";
        if (n.Has(NodeFlags.Incomplete)) return "Not scanned";
        if (n.Has(NodeFlags.HardLinkDuplicate)) return "Hard link · counted once";
        if (n.Has(NodeFlags.CloudPlaceholder)) return "Online-only";
        return "";
    }

    [RelayCommand]
    private void Open() => _owner.Open(this);

    [RelayCommand]
    private void Reveal() => ElevationService.RevealInExplorer(Path);

    [RelayCommand]
    private void CopyPath() => ExplorerViewModel.CopyPaths([Path]);

    [RelayCommand]
    private Task DeleteAsync() => _owner.DeleteFromRowAsync(this);
}
