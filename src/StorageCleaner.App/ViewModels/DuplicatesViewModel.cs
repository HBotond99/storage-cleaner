using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StorageCleaner.Core.Deletion;
using StorageCleaner.Core.Duplicates;
using StorageCleaner.Core.Platform;
using StorageCleaner.Core.Scanning;
using StorageCleaner.Core.Util;

namespace StorageCleaner.App.ViewModels;

public sealed record ScopeChoice(string Label, FsNode Node)
{
    public override string ToString() => Label;
}

public sealed record CategoryChoice(string Label, FileCategory? Category)
{
    public override string ToString() => Label;
}

/// <summary>
/// The Duplicates page. Finds identical files in the loaded scan and lets the user choose, per group, which copies
/// to keep and which to delete. Nothing is ever marked for deletion automatically: the suggestion is only applied
/// when the user asks, and deletion is refused while any group would lose its last copy.
/// </summary>
public sealed partial class DuplicatesViewModel : ObservableObject
{
    private readonly ScanSessionViewModel _scan;
    private readonly DuplicateFinder _finder;
    private CancellationTokenSource? _cts;

    public DuplicatesViewModel(ScanSessionViewModel scan)
    {
        _scan = scan;
        _finder = new DuplicateFinder(AppServices.Safety, AppServices.Hashes, KeepAdvisor.ForCurrentUser(AppServices.Safety));
        Categories = [new CategoryChoice("All file types", null), .. FileCategories.All
            .Where(c => c != FileCategory.Folder)
            .Select(c => new CategoryChoice(FileCategories.DisplayName(c), c))];
        SelectedCategory = Categories[0];
        Scopes = [];
        Groups = [];
        ProgressText = Summary = Notice = "";
        _scan.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ScanSessionViewModel.LastResult) or nameof(ScanSessionViewModel.IsScanning)) RefreshScopes();
        };
        RefreshScopes();
    }

    public IReadOnlyList<CategoryChoice> Categories { get; }
    [ObservableProperty] public partial List<ScopeChoice> Scopes { get; set; }
    [ObservableProperty] public partial ScopeChoice? SelectedScope { get; set; }
    [ObservableProperty] public partial CategoryChoice SelectedCategory { get; set; }
    [ObservableProperty] public partial double MinSizeMb { get; set; } = 1;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(FindCommand)), NotifyPropertyChangedFor(nameof(NotSearching))]
    public partial bool IsSearching { get; set; }
    public bool NotSearching => !IsSearching;
    [ObservableProperty] public partial string ProgressText { get; set; }
    [ObservableProperty] public partial double ProgressValue { get; set; }
    [ObservableProperty] public partial bool ProgressIndeterminate { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(NoScan))] public partial bool HasScan { get; set; }
    public bool NoScan => !HasScan;
    [ObservableProperty] public partial bool HasResult { get; set; }
    [ObservableProperty] public partial string Summary { get; set; }
    /// <summary>Live count of groups and recoverable space (changes as copies are deleted).</summary>
    [ObservableProperty] public partial string GroupsText { get; set; } = "";
    [ObservableProperty] public partial string Notice { get; set; }
    [ObservableProperty] public partial bool HasNotice { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNoticeDetails))] public partial List<string> NoticeDetails { get; set; } = [];
    public bool HasNoticeDetails => NoticeDetails.Count > 0;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasGroups))] public partial bool NoGroupsFound { get; set; }
    public bool HasGroups => HasResult && Groups.Count > 0;

    public ObservableCollection<DuplicateGroupViewModel> Groups { get; }

    [ObservableProperty] public partial string MarkedText { get; set; } = "";
    [ObservableProperty] public partial bool HasMarked { get; set; }
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(DeleteMarkedCommand))]
    public partial bool CanDelete { get; set; }
    [ObservableProperty] public partial string DeleteBlockedText { get; set; } = "";
    [ObservableProperty] public partial bool IsDeleteBlocked { get; set; }

    /// <summary>Rebuilds the scope choices: the whole scan, and the Explorer's current folder if it is somewhere else.</summary>
    public void RefreshScopes()
    {
        var root = _scan.LastResult?.Root;
        HasScan = root is not null;
        var list = new List<ScopeChoice>();
        if (root is not null)
        {
            list.Add(new ScopeChoice($"Whole scan: {root.FullPath}", root));
            if (AppServices.Explorer.CurrentFolder is { } f && !ReferenceEquals(f, root) && IsInTree(f, root))
                list.Add(new ScopeChoice($"Explorer folder: {f.FullPath}", f));
        }
        var previous = SelectedScope?.Node;
        Scopes = list;
        SelectedScope = list.FirstOrDefault(s => ReferenceEquals(s.Node, previous)) ?? list.FirstOrDefault();
    }

    private static bool IsInTree(FsNode node, FsNode root)
    {
        for (var n = node; n is not null; n = n.Parent) if (ReferenceEquals(n, root)) return true;
        return false;
    }

    private bool CanFind() => !IsSearching;

    [RelayCommand(CanExecute = nameof(CanFind))]
    private async Task FindAsync()
    {
        if (SelectedScope is not { } scope) return;
        if (_scan.IsScanning)
        {
            Notice = "Wait for the scan to finish before looking for duplicates.";
            HasNotice = true;
            return;
        }
        var options = new DuplicateOptions
        {
            MinSize = (long)(Math.Max(0, double.IsNaN(MinSizeMb) ? 1 : MinSizeMb) * 1024 * 1024),
            Category = SelectedCategory.Category,
        };
        IsSearching = true;
        ProgressIndeterminate = true;
        ProgressValue = 0;
        ProgressText = "Grouping files by size…";
        _cts = new CancellationTokenSource();
        var progress = new Progress<DuplicateProgress>(OnProgress);
        try
        {
            var result = await _finder.FindAsync(scope.Node, options, progress, _cts.Token);
            ShowResult(result);
        }
        catch (Exception ex)
        {
            Notice = $"The search failed: {ex.Message}";
            HasNotice = true;
        }
        finally
        {
            IsSearching = false;
            _cts.Dispose();
            _cts = null;
        }
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    private void OnProgress(DuplicateProgress p)
    {
        switch (p.Stage)
        {
            case DuplicateStage.Collecting:
                ProgressIndeterminate = true;
                ProgressText = "Grouping files by size…";
                break;
            case DuplicateStage.Comparing:
                ProgressIndeterminate = false;
                ProgressValue = p.FilesTotal == 0 ? 0 : 100.0 * p.FilesDone / p.FilesTotal;
                ProgressText = $"Comparing the start and end of same-size files: {p.FilesDone:N0} of {p.FilesTotal:N0}";
                break;
            case DuplicateStage.Verifying:
                ProgressIndeterminate = false;
                ProgressValue = p.BytesTotal == 0 ? 100 : 100.0 * p.BytesDone / p.BytesTotal;
                ProgressText = $"Verifying identical content: {ByteSize.Format(p.BytesDone)} of {ByteSize.Format(p.BytesTotal)} " +
                               $"({p.FilesDone:N0} of {p.FilesTotal:N0} files)";
                break;
        }
    }

    private void ShowResult(DuplicateScanResult r)
    {
        Groups.Clear();
        foreach (var g in r.Groups) Groups.Add(new DuplicateGroupViewModel(this, g));
        HasResult = true;
        NoGroupsFound = Groups.Count == 0;
        OnPropertyChanged(nameof(HasGroups));

        string filter = $"{(r.Options.Category is { } c ? FileCategories.DisplayName(c).ToLowerInvariant() + " " : "")}files of {ByteSize.Format(r.Options.MinSize)} or more";
        Summary = (r.Cancelled ? "Search cancelled. The groups shown are confirmed identical, but there may be more. " : "")
            + $"Checked {r.CandidateFiles:N0} {filter} in {r.Scope.FullPath} · read {ByteSize.Format(r.BytesRead)} in {r.Elapsed.TotalSeconds:N1} s"
            + (r.SeekPenalty switch { false => " from an SSD", true => " from a hard disk, one file at a time", _ => "" })
            + (r.CacheHits > 0 ? $" ({r.CacheHits:N0} hashes reused from earlier searches)" : "") + ".";

        var notes = new List<string>();
        var details = new List<string>();
        if (r.Unreadable.Count > 0)
        {
            notes.Add($"{Count(r.Unreadable.Count, "file")} could not be read and {(r.Unreadable.Count == 1 ? "is" : "are")} not included.");
            details.AddRange(r.Unreadable.Take(500).Select(u => $"{u.Path}: {u.Message}"));
        }
        if (r.ChangedSinceScan.Count > 0)
        {
            notes.Add($"{Count(r.ChangedSinceScan.Count, "file")} changed or disappeared since the scan and {(r.ChangedSinceScan.Count == 1 ? "is" : "are")} not included. Scan again to include {(r.ChangedSinceScan.Count == 1 ? "it" : "them")}.");
            details.AddRange(r.ChangedSinceScan.Take(500).Select(p => $"{p}: changed since the scan"));
        }
        Notice = string.Join(" ", notes);
        NoticeDetails = details;
        HasNotice = notes.Count > 0;
        UpdateMarked();
    }

    private static bool ChangedSinceSearch(DuplicateCopy c)
    {
        try
        {
            var fi = new FileInfo(PathUtil.ToExtended(c.Path));
            return fi.Length != c.Node.Size || fi.LastWriteTimeUtc.ToFileTimeUtc() != c.LastWriteFileTime;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    internal static string Count(long n, string noun, string? plural = null) => n == 1 ? $"1 {noun}" : $"{n:N0} {plural ?? noun + "s"}";

    /// <summary>Recomputes the marked total and whether deletion is allowed (no group may lose every copy).</summary>
    internal void UpdateMarked()
    {
        long recoverable = Groups.Sum(g => g.Group.RecoverableBytes);
        GroupsText = !HasResult ? "" : Groups.Count == 0 ? "No duplicates found."
            : $"{Count(Groups.Count, "group")} of identical files · up to {ByteSize.Format(recoverable)} can be freed by keeping one copy of each";
        var marked = Groups.SelectMany(g => g.Copies).Where(c => c.MarkedForDelete).ToList();
        long bytes = marked.Where(c => !c.Copy.HasOtherHardLinks).Sum(c => c.Copy.SizeOnDisk);
        int invalid = Groups.Count(g => g.AllMarked);
        HasMarked = marked.Count > 0;
        MarkedText = HasMarked ? $"{Count(marked.Count, "copy", "copies")} marked for deletion · {ByteSize.Format(bytes)} on disk" : "";
        IsDeleteBlocked = invalid > 0;
        DeleteBlockedText = invalid == 0 ? "" : $"{Count(invalid, "group")} would lose every copy. Keep at least one copy in each group.";
        CanDelete = HasMarked && invalid == 0 && !IsSearching;
    }

    [RelayCommand]
    private void ApplyAllSuggestions()
    {
        foreach (var g in Groups) g.ApplySuggestion(update: false);
        UpdateMarked();
    }

    [RelayCommand]
    private void KeepAll()
    {
        foreach (var g in Groups) g.KeepEverything(update: false);
        UpdateMarked();
    }

    [RelayCommand(CanExecute = nameof(CanDelete))]
    private async Task DeleteMarkedAsync()
    {
        if (Groups.Any(g => g.AllMarked)) return; // also enforced by DeletionPlan and DeletionService
        var candidates = new List<DeletionCandidate>();
        foreach (var g in Groups)
        {
            var kept = g.Copies.Where(c => !c.MarkedForDelete)
                .Select(c => new KeptCopy(c.Copy.Path, c.Copy.Node.Size, c.Copy.LastWriteFileTime)).ToList();
            foreach (var c in g.Copies.Where(c => c.MarkedForDelete))
                candidates.Add(DeletionCandidate.FromNode(c.Copy.Node) with { Path = c.Copy.Path, KeptCopies = kept });
        }
        if (candidates.Count == 0) return;
        await Views.DeleteDialog.ShowForCandidatesAsync(candidates);
        RemoveDeletedCopies();
    }

    /// <summary>
    /// Drops copies that are no longer on disk, groups left with a single copy, and groups where a file changed since
    /// the search (they may no longer be identical; a new search will tell).
    /// </summary>
    internal void RemoveDeletedCopies()
    {
        int changedGroups = 0;
        foreach (var g in Groups.ToList())
        {
            g.Group.RemoveCopies(c => !File.Exists(PathUtil.ToExtended(c.Path)));
            if (g.Group.Copies.Count < 2) Groups.Remove(g);
            else if (g.Group.Copies.Any(ChangedSinceSearch)) { Groups.Remove(g); changedGroups++; }
            else g.Rebuild();
        }
        if (changedGroups > 0)
        {
            Notice = $"{Count(changedGroups, "group")} removed from the list because a file in {(changedGroups == 1 ? "it" : "them")} changed since the search. Search again to compare {(changedGroups == 1 ? "it" : "them")}.";
            NoticeDetails = [];
            HasNotice = true;
        }
        NoGroupsFound = HasResult && Groups.Count == 0;
        OnPropertyChanged(nameof(HasGroups));
        UpdateMarked();
    }
}

public sealed partial class DuplicateGroupViewModel : ObservableObject
{
    private readonly DuplicatesViewModel _owner;

    public DuplicateGroupViewModel(DuplicatesViewModel owner, DuplicateGroup group)
    {
        _owner = owner;
        Group = group;
        Copies = [];
        Rebuild();
    }

    public DuplicateGroup Group { get; }
    [ObservableProperty] public partial List<DuplicateCopyViewModel> Copies { get; set; }
    [ObservableProperty] public partial string Header { get; set; } = "";
    [ObservableProperty] public partial string Detail { get; set; } = "";
    [ObservableProperty] public partial bool AllMarked { get; set; }

    public string ApplySuggestionName => $"Apply suggestion for {Title}";
    public string KeepAllName => $"Keep all copies of {Title}";
    public string Title => Group.Copies.Count > 0 ? (Group.Suggested ?? Group.Copies[0]).Name : "";
    public string? Warning => Group.Warning;
    public bool HasWarning => Group.Warning is not null;
    public bool HasSuggestion => Group.Suggested is not null;
    public string SuggestionText => Group.Suggested is { } s ? $"Suggested: keep the copy in {s.Folder}. {Group.SuggestionReason}" : "";

    internal void Rebuild()
    {
        var marked = Copies.Where(c => c.MarkedForDelete).Select(c => c.Copy).ToHashSet();
        Copies = Group.Copies.Select(c => new DuplicateCopyViewModel(this, c, Group.Suggested == c) { MarkedForDelete = marked.Contains(c) }).ToList();
        Header = $"{Title}";
        Detail = $"{DuplicatesViewModel.Count(Group.Copies.Count, "copy", "copies")} · {ByteSize.Format(Group.Size)} each · " +
                 $"up to {ByteSize.Format(Group.RecoverableBytes)} can be freed";
        AllMarked = Copies.All(c => c.MarkedForDelete);
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(ApplySuggestionName));
        OnPropertyChanged(nameof(KeepAllName));
        OnPropertyChanged(nameof(SuggestionText));
        OnPropertyChanged(nameof(HasSuggestion));
    }

    internal void CopyMarkChanged()
    {
        AllMarked = Copies.Count > 0 && Copies.All(c => c.MarkedForDelete);
        _owner.UpdateMarked();
    }

    [RelayCommand]
    public void ApplySuggestion() => ApplySuggestion(update: true);

    internal void ApplySuggestion(bool update)
    {
        if (Group.Suggested is not { } keep) return; // keep-all groups are never marked
        foreach (var c in Copies) c.SetMarkSilently(!ReferenceEquals(c.Copy, keep));
        AllMarked = false;
        if (update) _owner.UpdateMarked();
    }

    [RelayCommand]
    public void KeepEverything() => KeepEverything(update: true);

    internal void KeepEverything(bool update)
    {
        foreach (var c in Copies) c.SetMarkSilently(false);
        AllMarked = false;
        if (update) _owner.UpdateMarked();
    }
}

public sealed partial class DuplicateCopyViewModel : ObservableObject
{
    private readonly DuplicateGroupViewModel _group;
    private bool _silent;

    public DuplicateCopyViewModel(DuplicateGroupViewModel group, DuplicateCopy copy, bool suggested)
    {
        _group = group;
        Copy = copy;
        IsSuggested = suggested;
    }

    public DuplicateCopy Copy { get; }
    public bool IsSuggested { get; }
    public string Name => Copy.Name;
    public string Folder => Copy.Folder;
    public string Path => Copy.Path;
    public string Modified => Copy.Node.LastWriteUtc == DateTime.MinValue ? "" : $"Modified {Copy.Node.LastWriteUtc.ToLocalTime():g}";
    public string SizeOnDiskText => ByteSize.Format(Copy.SizeOnDisk);
    public string Notes => string.Join(" ", new[]
    {
        Copy.InAppOrSystemArea ? "In a program or system folder." : null,
        Copy.HasOtherHardLinks ? "Has other hard links: deleting this name frees no space." : null,
    }.Where(s => s is not null));
    public bool HasNotes => Notes.Length > 0;
    public string ToggleName => $"Delete {Copy.Path}";

    [ObservableProperty] public partial bool MarkedForDelete { get; set; }

    partial void OnMarkedForDeleteChanged(bool value)
    {
        if (!_silent) _group.CopyMarkChanged();
    }

    internal void SetMarkSilently(bool value)
    {
        _silent = true;
        MarkedForDelete = value;
        _silent = false;
    }

    [RelayCommand]
    private void ShowInFileExplorer() => ElevationService.RevealInExplorer(Copy.Path);

    [RelayCommand]
    private void ShowInExplorerPage()
    {
        if (Copy.Node.Parent is not null) App.MainWindow?.ShowInExplorer(Copy.Node);
    }
}
