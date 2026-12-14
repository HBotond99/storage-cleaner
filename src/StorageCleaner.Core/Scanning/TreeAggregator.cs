namespace StorageCleaner.Core.Scanning;

/// <summary>Computes directory totals bottom-up and sorts children largest-first.</summary>
public static class TreeAggregator
{
    /// <summary>Orders by size on disk descending, then logical size, then name.</summary>
    public static readonly IComparer<FsNode> LargestFirst = Comparer<FsNode>.Create((a, b) =>
    {
        int c = b.SizeOnDisk.CompareTo(a.SizeOnDisk);
        if (c != 0) return c;
        c = b.Size.CompareTo(a.Size);
        return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
    });

    /// <summary>Recomputes every directory in the subtree (iterative, safe for very deep trees).</summary>
    public static void AggregateAll(FsNode root)
    {
        var stack = new Stack<(FsNode Node, bool ChildrenDone)>();
        stack.Push((root, false));
        while (stack.Count > 0)
        {
            var (node, childrenDone) = stack.Pop();
            if (!node.IsDirectory) continue;
            if (!childrenDone)
            {
                stack.Push((node, true));
                foreach (var child in node.Children)
                    if (child.IsDirectory) stack.Push((child, false));
            }
            else
            {
                AggregateOne(node);
            }
        }
    }

    /// <summary>
    /// Replaces duplicate name strings with one shared instance. On a typical system drive about 60% of names
    /// repeat (e.g. "package.json", "__init__.py"), so this saves tens of megabytes.
    /// </summary>
    public static void InternNames(FsNode root)
    {
        var pool = new Dictionary<string, string>(StringComparer.Ordinal);
        var stack = new Stack<FsNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            foreach (var c in n.Children)
            {
                if (pool.TryGetValue(c.Name, out var shared)) c.Name = shared;
                else pool.Add(c.Name, c.Name);
                if (c.Children.Length > 0) stack.Push(c);
            }
        }
    }

    /// <summary>Recomputes one directory from its (already correct) children.</summary>
    public static void AggregateOne(FsNode dir)
    {
        long size = 0, onDisk = 0, files = 0, folders = 0;
        foreach (var c in dir.Children)
        {
            if (c.IsDirectory)
            {
                size += c.Size;
                onDisk += c.SizeOnDisk;
                files += c.FileCount;
                folders += c.FolderCount + 1;
            }
            else
            {
                files++;
                if (!c.Has(NodeFlags.HardLinkDuplicate))
                {
                    size += c.Size;
                    onDisk += c.SizeOnDisk;
                }
            }
        }
        dir.Size = size;
        dir.SizeOnDisk = onDisk;
        dir.FileCount = files;
        dir.FolderCount = folders;
        if (dir.Children.Length > 1)
            Array.Sort(dir.Children, LargestFirst);
    }
}
