using StorageCleaner.Core.Deletion;
using StorageCleaner.Core.Scanning;
using StorageCleaner.Core.Util;

namespace StorageCleaner.Core.Cleanup;

/// <summary>What the user's temp folder holds, split into items old enough to offer for cleanup and recent ones.</summary>
public sealed record TempReport
{
    public required string Folder { get; init; }
    public required long TotalBytes { get; init; }
    /// <summary>Top-level items in the temp folder with nothing inside them modified within the minimum age.</summary>
    public required IReadOnlyList<FsNode> OldItems { get; init; }
    public required long OldBytes { get; init; }
    public required int RecentCount { get; init; }
    public required long RecentBytes { get; init; }
    public required int MinAgeDays { get; init; }
    /// <summary>Folders inside temp that could not be read (their size is not included).</summary>
    public required long UnreadableCount { get; init; }
}

public static class TempCleanup
{
    /// <summary>Measures the temp folder (a fresh scan, so the figures are current) and sorts its items by age.</summary>
    public static TempReport Analyze(string tempFolder, int minAgeDays, DateTime nowUtc, CancellationToken ct = default)
    {
        var scan = Scanner.Scan(tempFolder, cancellationToken: ct);
        return Classify(scan.Root, minAgeDays, nowUtc, scan.ErrorCount);
    }

    internal static TempReport Classify(FsNode root, int minAgeDays, DateTime nowUtc, long unreadable)
    {
        var cutoff = nowUtc.AddDays(-minAgeDays);
        var old = new List<FsNode>();
        int recentCount = 0;
        long recentBytes = 0;
        foreach (var child in root.Children)
        {
            // A folder counts as old only if nothing anywhere inside it changed recently, and it could be read fully.
            bool unreadableInside = child.Has(NodeFlags.AccessDenied) || child.Has(NodeFlags.Error) || child.Has(NodeFlags.Incomplete);
            if (!unreadableInside && NewestWriteUtc(child) < cutoff) old.Add(child);
            else { recentCount++; recentBytes += child.SizeOnDisk; }
        }
        return new TempReport
        {
            Folder = root.FullPath,
            TotalBytes = root.SizeOnDisk,
            OldItems = old,
            OldBytes = old.Sum(n => n.SizeOnDisk),
            RecentCount = recentCount,
            RecentBytes = recentBytes,
            MinAgeDays = minAgeDays,
            UnreadableCount = unreadable,
        };
    }

    /// <summary>The most recent write time of the item or anything inside it.</summary>
    public static DateTime NewestWriteUtc(FsNode node)
    {
        long newest = node.LastWriteFileTime;
        if (node.IsDirectory)
            foreach (var n in TreeQueries.EnumerateAll(node))
                if (n.LastWriteFileTime > newest) newest = n.LastWriteFileTime;
        return newest <= 0 ? DateTime.MinValue : DateTime.FromFileTimeUtc(newest);
    }

    /// <summary>
    /// Deletion candidates for the old items. When the main scan contains the same item, its node is used as the tag so
    /// the scan is updated after deletion; otherwise the candidate carries no tag.
    /// </summary>
    public static List<DeletionCandidate> Candidates(TempReport report, FsNode? mainScanRoot)
    {
        var list = new List<DeletionCandidate>();
        foreach (var n in report.OldItems)
        {
            var c = DeletionCandidate.FromNode(n);
            FsNode? main = mainScanRoot is not null && PathUtil.IsSameOrUnder(n.FullPath, mainScanRoot.FullPath)
                ? TreeEditor.FindByPath(mainScanRoot, n.FullPath) : null;
            list.Add(c with { Tag = main });
        }
        return list;
    }
}
