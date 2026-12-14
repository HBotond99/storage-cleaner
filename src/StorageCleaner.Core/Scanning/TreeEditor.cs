namespace StorageCleaner.Core.Scanning;

/// <summary>
/// Mutations of a scan tree after the scan: replacing a folder's contents with a fresh rescan, or removing an item.
/// Totals of all ancestors are recomputed. Not thread-safe: call on the thread that owns the tree (the UI thread).
/// </summary>
public static class TreeEditor
{
    private const NodeFlags ListingState = NodeFlags.Incomplete | NodeFlags.AccessDenied | NodeFlags.Error;

    /// <summary>
    /// Replaces the contents of <paramref name="dir"/> with those of <paramref name="fresh"/> (the root of a rescan of
    /// the same path). Hard links are deduplicated only within the rescanned folder.
    /// </summary>
    public static void ReplaceContents(FsNode dir, FsNode fresh)
    {
        if (!dir.IsDirectory) throw new ArgumentException("Not a directory.", nameof(dir));
        foreach (var c in fresh.Children) c.Parent = dir;
        dir.Children = fresh.Children;
        dir.Flags = (dir.Flags & ~ListingState) | (fresh.Flags & ListingState);
        dir.LastWriteFileTime = fresh.LastWriteFileTime;
        dir.Size = fresh.Size;
        dir.SizeOnDisk = fresh.SizeOnDisk;
        dir.FileCount = fresh.FileCount;
        dir.FolderCount = fresh.FolderCount;
        PropagateUp(dir);
    }

    /// <summary>Removes <paramref name="node"/> from its parent. Returns false for the root.</summary>
    public static bool Remove(FsNode node)
    {
        var parent = node.Parent;
        if (parent is null) return false;
        parent.Children = parent.Children.Where(c => !ReferenceEquals(c, node)).ToArray();
        node.Parent = null;
        TreeAggregator.AggregateOne(parent);
        PropagateUp(parent);
        return true;
    }

    /// <summary>Recomputes totals for every ancestor of <paramref name="node"/>.</summary>
    public static void PropagateUp(FsNode node)
    {
        for (var p = node.Parent; p != null; p = p.Parent)
            TreeAggregator.AggregateOne(p);
    }

    /// <summary>Finds the node for <paramref name="fullPath"/> under <paramref name="root"/>, or null.</summary>
    public static FsNode? FindByPath(FsNode root, string fullPath)
    {
        string rootPath = root.Name;
        if (!Util.PathUtil.IsSameOrUnder(fullPath, rootPath)) return null;
        var rest = fullPath[rootPath.Length..].Trim('\\');
        var node = root;
        if (rest.Length == 0) return node;
        foreach (var part in rest.Split('\\'))
        {
            node = node.Children.FirstOrDefault(c => string.Equals(c.Name, part, StringComparison.OrdinalIgnoreCase));
            if (node is null) return null;
        }
        return node;
    }
}
