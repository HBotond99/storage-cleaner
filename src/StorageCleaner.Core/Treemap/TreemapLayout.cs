using StorageCleaner.Core.Scanning;

namespace StorageCleaner.Core.Treemap;

public readonly record struct RectD(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public double Area => Width * Height;
    public bool Contains(double x, double y) => x >= X && x < Right && y >= Y && y < Bottom;
    public RectD Deflate(double d) => new(X + d, Y + d, Math.Max(0, Width - 2 * d), Math.Max(0, Height - 2 * d));
}

public enum TileKind
{
    /// <summary>A file.</summary>
    File,
    /// <summary>A folder whose contents are laid out inside it (it has a frame and maybe a header).</summary>
    Folder,
    /// <summary>A folder too small (or too deep) to open up: drawn as one solid tile.</summary>
    CollapsedFolder,
    /// <summary>Several items too small to draw individually, merged into one tile.</summary>
    SmallItems,
}

/// <summary>One laid-out rectangle. Tiles form a tree mirroring the layout, used for O(depth) hit testing.</summary>
public sealed class TreemapTile
{
    internal TreemapTile(FsNode? node, TileKind kind, RectD rect, int depth, TreemapTile? parent)
    {
        Node = node;
        Kind = kind;
        Rect = rect;
        Depth = depth;
        Parent = parent;
    }

    /// <summary>The item, or for <see cref="TileKind.SmallItems"/> the folder that contains them.</summary>
    public FsNode? Node { get; }
    public TileKind Kind { get; internal set; }
    public RectD Rect { get; }
    public int Depth { get; }
    public TreemapTile? Parent { get; }
    public List<TreemapTile> Children { get; } = [];
    /// <summary>Header strip for an opened folder (name and size), if there was room for one.</summary>
    public RectD? Header { get; internal set; }
    /// <summary>For <see cref="TileKind.SmallItems"/>: how many items and how much space they represent.</summary>
    public int SmallItemCount { get; internal set; }
    public long SmallItemBytes { get; internal set; }

    public long Bytes => Kind == TileKind.SmallItems ? SmallItemBytes : Node?.SizeOnDisk ?? 0;
}

public sealed record TreemapOptions
{
    /// <summary>Gap between a folder's frame and its contents.</summary>
    public double Padding { get; init; } = 2;
    public double HeaderHeight { get; init; } = 17;
    /// <summary>A folder gets a header only if it is at least this wide and tall.</summary>
    public double MinHeaderWidth { get; init; } = 60;
    public double MinHeaderHeight { get; init; } = 44;
    /// <summary>A folder is opened only if both sides are at least this long.</summary>
    public double MinOpenSize { get; init; } = 10;
    /// <summary>Items whose tile would be smaller than this (px²) are merged into one "small items" tile.</summary>
    public double MinTileArea { get; init; } = 4;
    /// <summary>Hard cap on tiles, so huge trees stay fast. Shallow levels are laid out first.</summary>
    public int MaxTiles { get; init; } = 60_000;
    /// <summary>Levels below the root that may be opened.</summary>
    public int MaxDepth { get; init; } = 64;
}

public sealed class TreemapResult
{
    internal TreemapResult(TreemapTile root, int count, bool capped)
    {
        Root = root;
        TileCount = count;
        Capped = capped;
    }

    public TreemapTile Root { get; }
    public int TileCount { get; }
    /// <summary>True if <see cref="TreemapOptions.MaxTiles"/> stopped deeper folders from opening.</summary>
    public bool Capped { get; }

    /// <summary>All tiles, parents before children (draw order).</summary>
    public IEnumerable<TreemapTile> Tiles()
    {
        var queue = new Queue<TreemapTile>();
        queue.Enqueue(Root);
        while (queue.Count > 0)
        {
            var t = queue.Dequeue();
            yield return t;
            foreach (var c in t.Children) queue.Enqueue(c);
        }
    }

    /// <summary>The deepest tile containing the point, or null if outside.</summary>
    public TreemapTile? HitTest(double x, double y)
    {
        if (!Root.Rect.Contains(x, y)) return null;
        var t = Root;
        while (true)
        {
            TreemapTile? next = null;
            foreach (var c in t.Children)
                if (c.Rect.Contains(x, y)) { next = c; break; }
            if (next is null) return t;
            t = next;
        }
    }

    /// <summary>The tile showing <paramref name="node"/>, if it is visible as its own tile.</summary>
    public TreemapTile? Find(FsNode node)
    {
        // Walk down along node's ancestor chain instead of scanning every tile.
        var chain = new Stack<FsNode>();
        for (var n = node; n != null; n = n.Parent)
        {
            chain.Push(n);
            if (ReferenceEquals(n, Root.Node)) break;
        }
        if (!ReferenceEquals(chain.Peek(), Root.Node)) return null;
        chain.Pop();
        var t = Root;
        while (chain.Count > 0)
        {
            var want = chain.Pop();
            var next = t.Children.FirstOrDefault(c => c.Kind != TileKind.SmallItems && ReferenceEquals(c.Node, want));
            if (next is null) return null;
            t = next;
        }
        return t;
    }
}

/// <summary>
/// Nested squarified treemap (Bruls, Huizing &amp; van Wijk): rectangles stay close to square, so sizes are easy to
/// compare. Area is proportional to size on disk. Folders are opened breadth-first until tiles get too small or the
/// tile cap is reached; items too small to see are merged into one tile per folder.
/// Pure computation on the scan tree: safe to run on a background thread while the tree is not being modified.
/// </summary>
public static class TreemapLayout
{
    public static TreemapResult Compute(FsNode root, double width, double height, TreemapOptions? options = null,
        CancellationToken ct = default)
    {
        var o = options ?? new TreemapOptions();
        var rootRect = new RectD(0, 0, Math.Max(0, width), Math.Max(0, height));
        var rootTile = new TreemapTile(root, root.IsDirectory ? TileKind.Folder : TileKind.File, rootRect, 0, null);
        int count = 1;
        bool capped = false;

        var queue = new Queue<TreemapTile>();
        if (root.IsDirectory) queue.Enqueue(rootTile);
        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var folder = queue.Dequeue();
            var dir = folder.Node!;

            // Content area: inside the padding, below the header (the root shows its name elsewhere, so no header).
            var content = folder.Depth == 0 ? folder.Rect : folder.Rect.Deflate(o.Padding);
            if (folder.Depth > 0 && content.Width >= o.MinHeaderWidth && content.Height >= o.MinHeaderHeight)
            {
                folder.Header = new RectD(content.X, content.Y, content.Width, o.HeaderHeight);
                content = new RectD(content.X, content.Y + o.HeaderHeight, content.Width, content.Height - o.HeaderHeight);
            }
            if (content.Width < 1 || content.Height < 1) continue;

            // Children worth drawing, largest first (FsNode children are already sorted that way).
            var items = new List<(FsNode? Node, double Size)>();
            long total = 0;
            foreach (var c in dir.Children)
            {
                if (c.Has(NodeFlags.HardLinkDuplicate) || c.SizeOnDisk <= 0) continue;
                total += c.SizeOnDisk;
            }
            if (total <= 0) continue;

            double scale = content.Area / total;
            long smallBytes = 0;
            int smallCount = 0;
            foreach (var c in dir.Children)
            {
                if (c.Has(NodeFlags.HardLinkDuplicate) || c.SizeOnDisk <= 0) continue;
                if (smallCount > 0 || c.SizeOnDisk * scale < o.MinTileArea)
                {
                    smallBytes += c.SizeOnDisk;
                    smallCount++;
                }
                else items.Add((c, c.SizeOnDisk));
            }
            // One merged tile for the tail of tiny items, if it is itself big enough to see.
            if (smallCount > 0 && smallBytes * scale >= o.MinTileArea) items.Add((null, smallBytes));

            if (count + items.Count > o.MaxTiles)
            {
                capped = true;
                folder.ConvertToCollapsed();
                continue;
            }

            var rects = Squarify(items.Select(i => i.Size * scale).ToList(), content);
            for (int i = 0; i < items.Count; i++)
            {
                var (node, _) = items[i];
                var r = rects[i];
                TreemapTile tile;
                if (node is null)
                {
                    tile = new TreemapTile(dir, TileKind.SmallItems, r, folder.Depth + 1, folder)
                    {
                        SmallItemCount = smallCount,
                        SmallItemBytes = smallBytes,
                    };
                }
                else if (!node.IsDirectory)
                {
                    tile = new TreemapTile(node, TileKind.File, r, folder.Depth + 1, folder);
                }
                else
                {
                    bool open = node.Children.Length > 0 && r.Width >= o.MinOpenSize && r.Height >= o.MinOpenSize
                                && folder.Depth + 1 <= o.MaxDepth;
                    tile = new TreemapTile(node, open ? TileKind.Folder : TileKind.CollapsedFolder, r, folder.Depth + 1, folder);
                    if (open) queue.Enqueue(tile);
                }
                folder.Children.Add(tile);
                count++;
            }
        }

        return new TreemapResult(rootTile, count, capped);
    }

    /// <summary>
    /// Squarified layout of <paramref name="areas"/> (sorted descending, summing to the rectangle's area) in
    /// <paramref name="bounds"/>. Returns one rectangle per area, in input order.
    /// </summary>
    internal static RectD[] Squarify(IReadOnlyList<double> areas, RectD bounds)
    {
        var result = new RectD[areas.Count];
        var free = bounds;
        int start = 0;
        while (start < areas.Count)
        {
            double side = Math.Min(free.Width, free.Height);
            if (side <= 0)
            {
                for (int i = start; i < areas.Count; i++) result[i] = new RectD(free.X, free.Y, 0, 0);
                break;
            }

            // Grow the row while the worst aspect ratio improves.
            int end = start + 1;
            double rowSum = areas[start];
            double worst = Worst(areas, start, end, rowSum, side);
            while (end < areas.Count)
            {
                double nextSum = rowSum + areas[end];
                double nextWorst = Worst(areas, start, end + 1, nextSum, side);
                if (nextWorst > worst) break;
                rowSum = nextSum;
                worst = nextWorst;
                end++;
            }

            // Lay the row along the shorter side of the free area.
            bool horizontal = free.Width >= free.Height; // row is a vertical strip on the left when the area is wide
            double thickness = rowSum / side;
            if (end == areas.Count) thickness = horizontal ? free.Width : free.Height; // last row fills the rest exactly
            double offset = 0;
            for (int i = start; i < end; i++)
            {
                double length = i == end - 1 ? side - offset : rowSum > 0 ? areas[i] / rowSum * side : 0;
                result[i] = horizontal
                    ? new RectD(free.X, free.Y + offset, thickness, length)
                    : new RectD(free.X + offset, free.Y, length, thickness);
                offset += length;
            }
            free = horizontal
                ? new RectD(free.X + thickness, free.Y, Math.Max(0, free.Width - thickness), free.Height)
                : new RectD(free.X, free.Y + thickness, free.Width, Math.Max(0, free.Height - thickness));
            start = end;
        }
        return result;
    }

    /// <summary>Worst (largest) aspect ratio in a row of areas[start..end) laid along a side of length <paramref name="side"/>.</summary>
    private static double Worst(IReadOnlyList<double> areas, int start, int end, double sum, double side)
    {
        if (sum <= 0) return double.MaxValue;
        double max = areas[start], min = areas[end - 1]; // sorted descending
        double s2 = side * side, sum2 = sum * sum;
        return Math.Max(s2 * max / sum2, sum2 / (s2 * Math.Max(min, double.Epsilon)));
    }

    private static void ConvertToCollapsed(this TreemapTile tile)
    {
        tile.Header = null;
        tile.Children.Clear();
        tile.Kind = TileKind.CollapsedFolder;
    }
}
