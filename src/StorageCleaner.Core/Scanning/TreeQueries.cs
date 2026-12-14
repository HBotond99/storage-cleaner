namespace StorageCleaner.Core.Scanning;

public static class TreeQueries
{
    /// <summary>The <paramref name="count"/> largest files (by size on disk) anywhere under <paramref name="root"/>.</summary>
    public static IReadOnlyList<FsNode> LargestFiles(FsNode root, int count)
    {
        var heap = new PriorityQueue<FsNode, long>(count + 1);
        foreach (var node in EnumerateFiles(root))
        {
            if (node.Has(NodeFlags.HardLinkDuplicate)) continue;
            if (heap.Count < count)
                heap.Enqueue(node, node.SizeOnDisk);
            else if (heap.TryPeek(out _, out long smallest) && node.SizeOnDisk > smallest)
                heap.EnqueueDequeue(node, node.SizeOnDisk);
        }
        var result = new List<FsNode>(heap.Count);
        while (heap.Count > 0) result.Add(heap.Dequeue());
        result.Reverse();
        return result;
    }

    /// <summary>The largest immediate sub-folders of <paramref name="dir"/>.</summary>
    public static IReadOnlyList<FsNode> LargestSubfolders(FsNode dir, int count)
        => dir.Children.Where(c => c.IsDirectory).OrderBy(c => c, TreeAggregator.LargestFirst).Take(count).ToList();

    public static IEnumerable<FsNode> EnumerateFiles(FsNode root)
    {
        var stack = new Stack<FsNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            foreach (var c in n.Children)
            {
                if (c.IsDirectory) stack.Push(c);
                else yield return c;
            }
        }
    }

    public static IEnumerable<FsNode> EnumerateAll(FsNode root)
    {
        var stack = new Stack<FsNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            yield return n;
            for (int i = n.Children.Length - 1; i >= 0; i--) stack.Push(n.Children[i]);
        }
    }
}
