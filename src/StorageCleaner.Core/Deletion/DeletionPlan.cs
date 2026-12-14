using StorageCleaner.Core.Safety;
using StorageCleaner.Core.Scanning;
using StorageCleaner.Core.Util;

namespace StorageCleaner.Core.Deletion;

public enum DeletionMode
{
    /// <summary>Move to the Recycle Bin (recoverable; space is freed only when the bin is emptied).</summary>
    RecycleBin,
    /// <summary>Delete permanently (frees space immediately; cannot be undone).</summary>
    Permanent,
}

/// <summary>Something the user asked to delete, as it looked in the scan.</summary>
public sealed record DeletionCandidate
{
    public required string Path { get; init; }
    public required bool IsDirectory { get; init; }
    /// <summary>Junction, symbolic link or mount point: only the link itself is ever removed.</summary>
    public bool IsLink { get; init; }
    public long Size { get; init; }
    public long SizeOnDisk { get; init; }
    /// <summary>FILETIME from the scan; for files the deletion is skipped if the file changed since.</summary>
    public long LastWriteFileTime { get; init; }
    public bool IsHardLinkDuplicate { get; init; }
    public bool IsCloudPlaceholder { get; init; }
    /// <summary>Size unknown because the folder could not be read or was not scanned.</summary>
    public bool SizeUnknown { get; init; }
    /// <summary>Caller's own reference (e.g. the tree node) so results can be mapped back.</summary>
    public object? Tag { get; init; }
    /// <summary>
    /// Set when this is a redundant duplicate: the identical copies the user chose to keep. The item is only deleted
    /// if at least one of them is not being deleted too and, right before deletion, still exists unchanged.
    /// </summary>
    public IReadOnlyList<KeptCopy>? KeptCopies { get; init; }

    public static DeletionCandidate FromNode(FsNode node) => new()
    {
        Path = node.FullPath,
        IsDirectory = node.IsDirectory,
        IsLink = node.Has(NodeFlags.LinkNotFollowed) || (node.Attributes & FileAttributes.ReparsePoint) != 0 && Scanner.IsNameSurrogate(node.ReparseTag),
        Size = node.Size,
        SizeOnDisk = node.SizeOnDisk,
        LastWriteFileTime = node.LastWriteFileTime,
        IsHardLinkDuplicate = node.Has(NodeFlags.HardLinkDuplicate),
        IsCloudPlaceholder = node.Has(NodeFlags.CloudPlaceholder),
        SizeUnknown = node.Has(NodeFlags.AccessDenied) || node.Has(NodeFlags.Incomplete) || node.Has(NodeFlags.Error),
        Tag = node,
    };
}

/// <summary>A copy of a duplicate that must survive, as it looked when the duplicates were found.</summary>
public sealed record KeptCopy(string Path, long Size, long LastWriteFileTime);

public sealed class PlannedItem
{
    internal PlannedItem(DeletionCandidate candidate, SafetyVerdict verdict, string normalizedPath)
    {
        Candidate = candidate;
        Verdict = verdict;
        Path = normalizedPath;
    }

    public DeletionCandidate Candidate { get; }
    public string Path { get; }
    public SafetyVerdict Verdict { get; }
    public bool IsCaution => Verdict.Level == SafetyLevel.Caution;
    public List<string> Notes { get; } = [];

    /// <summary>Real location of the parent folder at planning time (links resolved).</summary>
    internal string? ParentFinalPathAtPlan { get; set; }

    /// <summary>Space this item is expected to free (0 for extra hard links and online-only files).</summary>
    public long ExpectedBytes => Candidate.IsHardLinkDuplicate || Candidate.IsLink ? 0 : Candidate.SizeOnDisk;
}

/// <summary>
/// A checked list of what will be deleted. Built from candidates via <see cref="Create"/>: blocked items are separated
/// out with their reasons, duplicates and items inside other selected folders are dropped, and every item carries its
/// safety verdict and explanatory notes. Nothing is deleted by creating a plan.
/// </summary>
public sealed class DeletionPlan
{
    private DeletionPlan(List<PlannedItem> items, List<PlannedItem> blocked)
    {
        Items = items;
        Blocked = blocked;
    }

    /// <summary>Items that will be deleted if the user confirms.</summary>
    public IReadOnlyList<PlannedItem> Items { get; }
    /// <summary>Items that the safety policy refuses to delete. They are never executed.</summary>
    public IReadOnlyList<PlannedItem> Blocked { get; }

    public long ExpectedBytes => Items.Sum(i => i.ExpectedBytes);
    public bool HasUnknownSizes => Items.Any(i => i.Candidate.SizeUnknown);
    public int CautionCount => Items.Count(i => i.IsCaution);
    /// <summary>True when the user must explicitly acknowledge the cautions before deletion is allowed.</summary>
    public bool RequiresAcknowledgement => CautionCount > 0;
    public bool IsEmpty => Items.Count == 0;

    public static DeletionPlan Create(IEnumerable<DeletionCandidate> candidates, SafetyPolicy policy)
    {
        var normalized = new List<(DeletionCandidate C, string Path)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in candidates)
        {
            string p;
            try { p = PathUtil.Normalize(c.Path); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (seen.Add(p)) normalized.Add((c, p));
        }

        // Drop anything inside another selected folder: deleting the folder covers it, and counting both would double the size.
        // Blocked folders never count here: they won't be deleted, so they cover nothing.
        var folders = normalized
            .Where(x => x.C.IsDirectory && !x.C.IsLink && policy.Evaluate(x.Path, true).Level != SafetyLevel.Blocked)
            .Select(x => x.Path).ToList();
        var items = new List<PlannedItem>();
        var blocked = new List<PlannedItem>();
        // Everything that would go: used to make sure a duplicate never takes its last kept copy with it.
        var deletedPaths = new HashSet<string>(normalized.Select(x => x.Path), StringComparer.OrdinalIgnoreCase);
        bool WouldBeDeleted(string path)
        {
            string k;
            try { k = PathUtil.Normalize(path); } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return true; }
            return deletedPaths.Contains(k) || folders.Any(f => PathUtil.IsStrictlyUnder(k, f));
        }

        foreach (var (c, p) in normalized)
        {
            if (folders.Any(f => PathUtil.IsStrictlyUnder(p, f))) continue;

            if (c.KeptCopies is { } kept)
            {
                var survivors = kept.Where(k => !WouldBeDeleted(k.Path)).ToList();
                if (survivors.Count == 0)
                {
                    blocked.Add(new PlannedItem(c, new SafetyVerdict(SafetyLevel.Blocked,
                        "Every copy of this file would be deleted. At least one copy is always kept."), p));
                    continue;
                }
            }

            const string cloudWarning =
                "Synced with a cloud service: deleting it here also deletes it from the cloud and your other devices.";
            var verdict = policy.Evaluate(p, c.IsDirectory);
            bool cloud = c.IsCloudPlaceholder || IsInOneDrive(p);
            if (cloud && verdict.Level == SafetyLevel.Normal)
                verdict = new SafetyVerdict(SafetyLevel.Caution, cloudWarning);

            var item = new PlannedItem(c, verdict, p);
            if (cloud && verdict.Reason != cloudWarning) item.Notes.Add(cloudWarning);
            if (c.IsLink) item.Notes.Add("This is a link (junction or symbolic link). Only the link is removed; the folder it points to is not touched.");
            if (c.IsHardLinkDuplicate) item.Notes.Add("Hard link: the same data has another name elsewhere, so deleting this frees no space by itself.");
            if (c.SizeUnknown) item.Notes.Add("Its size is unknown because it could not be read during the scan.");
            if (c.KeptCopies is { Count: > 0 } keptCopies)
                item.Notes.Add(keptCopies.Count == 1 ? $"Duplicate. The copy kept is {keptCopies[0].Path}"
                    : $"Duplicate. {keptCopies.Count} copies are kept, e.g. {keptCopies[0].Path}");
            if (verdict.Advice is { } advice) item.Notes.Add(advice);

            if (verdict.Level == SafetyLevel.Blocked) blocked.Add(item);
            else
            {
                item.ParentFinalPathAtPlan = Path.GetDirectoryName(p) is { } parent ? NativeFs.FinalPath(parent) : null;
                items.Add(item);
            }
        }

        return new DeletionPlan(items, blocked);
    }

    private static readonly string[] OneDriveRoots = new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }
        .Select(Environment.GetEnvironmentVariable)
        .Where(v => !string.IsNullOrWhiteSpace(v))
        .Select(v => { try { return PathUtil.Normalize(v!); } catch { return null; } })
        .Where(v => v is not null)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray()!;

    private static bool IsInOneDrive(string path) => OneDriveRoots.Any(r => PathUtil.IsStrictlyUnder(path, r));
}
