using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Media;
using StorageCleaner.App.Controls;
using StorageCleaner.Core.Platform;
using StorageCleaner.Core.Scanning;
using StorageCleaner.Core.Treemap;
using StorageCleaner.Core.Util;

namespace StorageCleaner.App.ViewModels;

public sealed record LegendItem(string Label, SolidColorBrush Brush);

/// <summary>
/// The treemap page: one folder of the scan drawn as nested rectangles sized by space on disk.
/// Click selects, Ctrl+click adds to the selection, double-click zooms into a folder.
/// </summary>
public sealed partial class TreemapViewModel : ObservableObject
{
    private readonly ScanSessionViewModel _scan;
    private readonly Stack<FsNode> _back = new();
    private double _width, _height;
    private bool _unknownInView; // some folder in the current view could not be read or was not scanned

    public TreemapViewModel(ScanSessionViewModel scan)
    {
        _scan = scan;
        HoverTitle = HoverDetail = SelectionText = Notice = "";
        _scan.ScanFinished += (_, r) =>
        {
            _back.Clear();
            Show(r.Root, remember: false);
        };
        _scan.TreeChanged += (_, _) => OnTreeChanged();
        if (_scan.LastResult is { } last) Show(last.Root, remember: false);
    }

    public ObservableCollection<Crumb> Crumbs { get; } = [];
    public ObservableCollection<FsNode> Selected { get; } = [];

    public IReadOnlyList<LegendItem> Legend { get; } =
    [
        .. FileCategories.All.Where(c => c != FileCategory.Folder)
            .Select(c => new LegendItem(FileCategories.DisplayName(c), CategoryPalette.BrushOf(c))),
        new LegendItem("Unopened folder", new SolidColorBrush(Dim(CategoryPalette.ColorOf(FileCategory.Folder)))),
        new LegendItem("Many small items", new SolidColorBrush(Windows.UI.Color.FromArgb(255, 92, 92, 92))),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasScan), nameof(NoScan))]
    [NotifyCanExecuteChangedFor(nameof(GoUpCommand), nameof(ShowRootInExplorerCommand))]
    public partial FsNode? Root { get; set; }

    [ObservableProperty] public partial TreemapResult? Result { get; set; }
    [ObservableProperty] public partial string HoverTitle { get; set; }
    [ObservableProperty] public partial string HoverDetail { get; set; }
    [ObservableProperty] public partial string SelectionText { get; set; }
    [ObservableProperty] public partial bool HasSelection { get; set; }
    [ObservableProperty] public partial bool HasSingleSelection { get; set; }
    [ObservableProperty] public partial bool HasSingleFolderSelection { get; set; }
    [ObservableProperty] public partial string Notice { get; set; }
    [ObservableProperty] public partial bool HasNotice { get; set; }

    public bool HasScan => Root is not null;
    public bool NoScan => Root is null;
    public bool CanGoBack => _back.Count > 0;

    /// <summary>Raised when the selection changed so the canvas can redraw outlines.</summary>
    public event EventHandler? SelectionChanged;

    // ---- Layout -----------------------------------------------------------------------------

    public void SetSize(double width, double height)
    {
        if (Math.Abs(width - _width) < 0.5 && Math.Abs(height - _height) < 0.5) return;
        _width = width;
        _height = height;
        Relayout();
    }

    private void Relayout()
    {
        if (Root is not { } root || _width < 1 || _height < 1)
        {
            Result = null;
            return;
        }
        // The tree is only modified on the UI thread and a layout of a whole drive takes ~20 ms, so run it here.
        var result = TreemapLayout.Compute(root, _width, _height);
        Result = result;

        Notice = string.Join(" ", new[]
        {
            _unknownInView ? "Some folders here could not be read or were not scanned. Their size is unknown, so they are not shown." : "",
            result.Capped ? "Very detailed: some deeper folders are drawn as single tiles. Zoom in to see inside them." : "",
        }.Where(s => s.Length > 0));
        HasNotice = Notice.Length > 0;
    }

    // ---- Navigation -------------------------------------------------------------------------

    /// <summary>Shows <paramref name="node"/> (a folder), or the folder containing it (a file), and selects the file.</summary>
    public void NavigateTo(FsNode node)
    {
        var folder = node.IsDirectory ? node : node.Parent;
        if (folder is null) return;
        Show(folder, remember: true);
        if (!node.IsDirectory) SetSelection([node]);
    }

    private void Show(FsNode folder, bool remember)
    {
        if (remember && Root is not null && !ReferenceEquals(Root, folder)) _back.Push(Root);
        Root = folder;
        OnPropertyChanged(nameof(CanGoBack));
        GoBackCommand.NotifyCanExecuteChanged();

        Crumbs.Clear();
        var chain = new List<FsNode>();
        for (var n = folder; n != null; n = n.Parent) chain.Add(n);
        chain.Reverse();
        foreach (var n in chain) Crumbs.Add(new Crumb(n.Parent is null ? n.Name.TrimEnd('\\') : n.Name, n));

        SetSelection([]);
        SetHover(null);
        _unknownInView = HasUnknownBelow(folder);
        Relayout();
    }

    private static bool HasUnknownBelow(FsNode folder) => TreeQueries.EnumerateAll(folder)
        .Any(n => n.IsDirectory && (n.Has(NodeFlags.AccessDenied) || n.Has(NodeFlags.Incomplete) || n.Has(NodeFlags.Error)));

    [RelayCommand(CanExecute = nameof(CanGoUp))]
    private void GoUp()
    {
        if (Root?.Parent is { } parent) Show(parent, remember: true);
    }

    private bool CanGoUp() => Root?.Parent is not null;

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void GoBack()
    {
        while (_back.Count > 0)
        {
            var target = _back.Pop();
            if (IsAttached(target))
            {
                Show(target, remember: false);
                return;
            }
        }
        OnPropertyChanged(nameof(CanGoBack));
        GoBackCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(HasRoot))]
    private void ShowRootInExplorer()
    {
        if (Root is { } r) App.MainWindow?.ShowInExplorer(r);
    }

    private bool HasRoot() => Root is not null;

    // ---- Pointer ----------------------------------------------------------------------------

    public void SetHover(TreemapTile? tile)
    {
        if (tile is null || Root is null || ReferenceEquals(tile.Node, Root) && tile.Kind != TileKind.SmallItems)
        {
            HoverTitle = Root is null ? "" : $"{Root.FullPath}";
            HoverDetail = Root is null ? "" :
                $"{ByteSize.Format(Root.SizeOnDisk)} on disk · {Files(Root.FileCount)} · point at a tile for details, double-click a folder to zoom in";
            return;
        }

        double share = Root.SizeOnDisk > 0 ? (double)tile.Bytes / Root.SizeOnDisk : 0;
        string pct = share >= 0.001 ? $"{share * 100:0.0}%" : "<0.1%";
        if (tile.Kind == TileKind.SmallItems)
        {
            HoverTitle = $"{tile.SmallItemCount:N0} smaller items in {tile.Node!.Name}";
            HoverDetail = $"{ByteSize.Format(tile.SmallItemBytes)} together · {pct} of this view · double-click to zoom into {tile.Node.Name}";
            return;
        }

        var n = tile.Node!;
        HoverTitle = n.FullPath;
        string kind = n.IsDirectory
            ? $"Folder · {Files(n.FileCount)}" + (tile.Kind == TileKind.CollapsedFolder ? " · double-click to see inside" : "")
            : ShellFileTypes.TypeNameFor(n.Name, false);
        string modified = n.LastWriteFileTime > 0 ? $" · modified {n.LastWriteUtc.ToLocalTime():d}" : "";
        HoverDetail = $"{ByteSize.Format(n.SizeOnDisk)} · {pct} of this view · {kind}{modified}";
    }

    private static string Files(long n) => n == 1 ? "1 file" : $"{n:N0} files";

    public void Click(TreemapTile? tile, bool control)
    {
        var node = Selectable(tile);
        if (node is null)
        {
            if (!control) SetSelection([]);
            return;
        }
        if (control)
        {
            var list = Selected.ToList();
            if (!list.Remove(node)) list.Add(node);
            SetSelection(list);
        }
        else SetSelection([node]);
    }

    /// <summary>Right-click: keep a multi-selection that contains the tile, otherwise select just the tile.</summary>
    public void SelectForMenu(TreemapTile? tile)
    {
        var node = Selectable(tile);
        if (node is not null && !Selected.Contains(node)) SetSelection([node]);
    }

    public void DoubleClick(TreemapTile? tile)
    {
        if (tile is null) return;
        var folder = tile.Kind switch
        {
            TileKind.SmallItems => tile.Node,
            TileKind.Folder or TileKind.CollapsedFolder when !ReferenceEquals(tile.Node, Root) => tile.Node,
            _ => null,
        };
        if (folder is not null) Show(folder, remember: true);
    }

    private FsNode? Selectable(TreemapTile? tile) =>
        tile is null || tile.Kind == TileKind.SmallItems || ReferenceEquals(tile.Node, Root) ? null : tile.Node;

    // ---- Selection --------------------------------------------------------------------------

    private void SetSelection(IEnumerable<FsNode> nodes)
    {
        Selected.Clear();
        foreach (var n in nodes) Selected.Add(n);
        HasSelection = Selected.Count > 0;
        HasSingleSelection = Selected.Count == 1;
        HasSingleFolderSelection = HasSingleSelection && Selected[0].IsDirectory;
        if (HasSelection)
        {
            // A folder and something inside it may both be selected: count that space once.
            var set = new HashSet<FsNode>(Selected, ReferenceEqualityComparer.Instance);
            long total = Selected.Where(n => !HasSelectedAncestor(n, set)).Sum(n => n.SizeOnDisk);
            SelectionText = Selected.Count == 1
                ? $"{Selected[0].Name} · {ByteSize.Format(total)} on disk"
                : $"{Selected.Count:N0} selected · {ByteSize.Format(total)} on disk";
        }
        else SelectionText = "";
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private static bool HasSelectedAncestor(FsNode n, HashSet<FsNode> set)
    {
        for (var p = n.Parent; p != null; p = p.Parent)
            if (set.Contains(p)) return true;
        return false;
    }

    [RelayCommand]
    private void ClearSelection() => SetSelection([]);

    [RelayCommand]
    private void ZoomIntoSelected()
    {
        if (Selected is [{ IsDirectory: true } folder]) Show(folder, remember: true);
    }

    [RelayCommand]
    private void ShowSelectedInExplorer()
    {
        if (Selected.Count >= 1) App.MainWindow?.ShowInExplorer(Selected[0]);
    }

    [RelayCommand]
    private void RevealSelected()
    {
        if (Selected.Count == 1) ElevationService.RevealInExplorer(Selected[0].FullPath);
    }

    [RelayCommand]
    private void CopySelectedPaths() => ExplorerViewModel.CopyPaths(Selected.Select(n => n.FullPath));

    [RelayCommand]
    private Task DeleteSelectedAsync() => Views.DeleteDialog.ShowForAsync(Selected.ToList());

    // ---- Tree changes -----------------------------------------------------------------------

    private void OnTreeChanged()
    {
        var root = Root;
        if (root is null) return;
        while (!IsAttached(root) && root.Parent is not null) root = root.Parent;
        var keep = Selected.Where(IsAttached).ToList();
        if (!ReferenceEquals(root, Root) || !IsAttached(root))
        {
            Show(IsAttached(root) ? root : _scan.LastResult!.Root, remember: false);
            return;
        }
        SetSelection(keep);
        SetHover(null);
        _unknownInView = HasUnknownBelow(root);
        Relayout();
    }

    private bool IsAttached(FsNode node)
    {
        var n = node;
        while (n.Parent is not null)
        {
            if (!n.Parent.Children.Contains(n)) return false;
            n = n.Parent;
        }
        return ReferenceEquals(n, _scan.LastResult?.Root);
    }

    private static Windows.UI.Color Dim(Windows.UI.Color c) =>
        Windows.UI.Color.FromArgb(255, (byte)(c.R * 0.7), (byte)(c.G * 0.7), (byte)(c.B * 0.7));
}
