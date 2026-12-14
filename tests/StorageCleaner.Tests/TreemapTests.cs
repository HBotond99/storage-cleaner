using StorageCleaner.Core.Scanning;
using StorageCleaner.Core.Treemap;

namespace StorageCleaner.Tests;

public sealed class TreemapTests : IDisposable
{
    private readonly Sandbox _sb = new();
    public void Dispose() => _sb.Dispose();

    private const double Eps = 1e-6;

    [Theory]
    [InlineData(800, 600)]
    [InlineData(300, 900)]
    [InlineData(1000, 37)]
    public void Squarify_fills_bounds_exactly_with_proportional_non_overlapping_rects(double w, double h)
    {
        var sizes = new double[] { 500, 300, 120, 80, 80, 40, 20, 10, 5, 1 };
        var bounds = new RectD(10, 20, w, h);
        double scale = bounds.Area / sizes.Sum();
        var areas = sizes.Select(s => s * scale).ToList();

        var rects = TreemapLayout.Squarify(areas, bounds);

        Assert.Equal(areas.Count, rects.Length);
        for (int i = 0; i < rects.Length; i++)
        {
            Assert.Equal(areas[i], rects[i].Area, 6);
            AssertInside(rects[i], bounds);
        }
        Assert.Equal(bounds.Area, rects.Sum(r => r.Area), 6);
        AssertNoOverlap(rects);
    }

    [Fact]
    public void Squarify_keeps_tiles_reasonably_square()
    {
        var areas = Enumerable.Repeat(1.0, 100).ToList();
        var rects = TreemapLayout.Squarify(areas.Select(a => a * 100).ToList(), new RectD(0, 0, 100, 100));
        double worst = rects.Max(r => Math.Max(r.Width / r.Height, r.Height / r.Width));
        Assert.True(worst < 3, $"worst aspect ratio {worst}");
    }

    [Fact]
    public void Layout_nests_folders_inside_their_parents_proportionally()
    {
        _sb.File(400 * 4096, "big", "a.bin");
        _sb.File(200 * 4096, "big", "b.bin");
        _sb.File(300 * 4096, "mid", "c.bin");
        _sb.File(100 * 4096, "d.bin");
        var scan = Scanner.Scan(_sb.Root);

        var map = TreemapLayout.Compute(scan.Root, 1000, 700);

        var root = map.Root;
        Assert.Equal(3, root.Children.Count);
        double total = root.Children.Sum(c => c.Bytes);
        foreach (var c in root.Children)
        {
            Assert.Equal(c.Bytes / total, c.Rect.Area / root.Rect.Area, 3);
            AssertInside(c.Rect, root.Rect);
        }
        AssertNoOverlap(root.Children.Select(c => c.Rect).ToArray());

        var big = root.Children.Single(c => c.Node!.Name == "big");
        Assert.Equal(TileKind.Folder, big.Kind);
        Assert.NotNull(big.Header);
        Assert.Equal(2, big.Children.Count);
        foreach (var c in big.Children)
        {
            AssertInside(c.Rect, big.Rect);
            Assert.True(c.Rect.Y >= big.Header!.Value.Bottom - Eps, "children sit below the header");
        }
    }

    [Fact]
    public void Tiny_items_are_merged_into_one_tile()
    {
        _sb.File(4096 * 2000, "huge.bin");
        for (int i = 0; i < 300; i++) _sb.File(4096, "tiny", $"f{i}.bin");
        var scan = Scanner.Scan(_sb.Root);

        var map = TreemapLayout.Compute(scan.Root, 60, 50, new TreemapOptions { MinTileArea = 4 }); // each tiny file ≈ 1 px²

        var tiny = map.Root.Children.Single(c => c.Node?.Name == "tiny");
        Assert.True(tiny.Children.Count < 300);
        var merged = tiny.Children.SingleOrDefault(c => c.Kind == TileKind.SmallItems)
                     ?? (tiny.Kind == TileKind.CollapsedFolder ? null : throw new Exception("expected a merged tile"));
        if (merged is not null)
        {
            Assert.True(merged.SmallItemCount > 0);
            Assert.Equal(merged.SmallItemCount * 4096L, merged.SmallItemBytes);
        }
    }

    [Fact]
    public void Tile_cap_collapses_deeper_folders_instead_of_exceeding_it()
    {
        for (int d = 0; d < 20; d++)
            for (int f = 0; f < 20; f++)
                _sb.File(4096 * (f + 1), $"d{d}", $"f{f}.bin");
        var scan = Scanner.Scan(_sb.Root);

        var map = TreemapLayout.Compute(scan.Root, 2000, 2000, new TreemapOptions { MaxTiles = 100 });

        Assert.True(map.Capped);
        Assert.True(map.TileCount <= 100);
        Assert.Equal(map.TileCount, map.Tiles().Count());
        Assert.Contains(map.Tiles(), t => t.Kind == TileKind.CollapsedFolder);
    }

    [Fact]
    public void Hit_test_and_find_return_the_deepest_tile()
    {
        var file = _sb.File(500 * 4096, "x", "y", "deep.bin");
        _sb.File(100 * 4096, "other.bin");
        var scan = Scanner.Scan(_sb.Root);
        var map = TreemapLayout.Compute(scan.Root, 800, 600);
        var node = TreeEditor.FindByPath(scan.Root, file)!;

        var tile = map.Find(node);
        Assert.NotNull(tile);
        Assert.Equal(TileKind.File, tile.Kind);
        var center = (tile.Rect.X + tile.Rect.Width / 2, tile.Rect.Y + tile.Rect.Height / 2);
        Assert.Same(tile, map.HitTest(center.Item1, center.Item2));
        Assert.Null(map.HitTest(-1, 5));
        // A point inside the folder header of "x" hits the folder, not something under it.
        var x = map.Find(TreeEditor.FindByPath(scan.Root, _sb.P("x"))!)!;
        Assert.NotNull(x.Header);
        Assert.Same(x, map.HitTest(x.Header!.Value.X + 5, x.Header.Value.Y + 5));
    }

    [Fact]
    public void Hard_link_duplicates_and_empty_items_get_no_area()
    {
        var a = _sb.File(300 * 4096, "a.bin");
        _sb.HardLink(_sb.P("a-link.bin"), a);
        _sb.File(0, "empty.txt");
        _sb.Dir("emptydir");
        var scan = Scanner.Scan(_sb.Root);

        var map = TreemapLayout.Compute(scan.Root, 400, 400);

        Assert.Single(map.Root.Children);
        Assert.Equal(400 * 400, map.Root.Children[0].Rect.Area, 3);
    }

    [Fact]
    public void Degenerate_sizes_do_not_throw()
    {
        _sb.File(4096, "one.bin");
        var scan = Scanner.Scan(_sb.Root);
        Assert.Single(TreemapLayout.Compute(scan.Root, 0, 0).Tiles());
        Assert.NotNull(TreemapLayout.Compute(scan.Root, 1, 1));
        var emptyRoot = Scanner.Scan(_sb.Dir("nothing")).Root;
        Assert.Empty(TreemapLayout.Compute(emptyRoot, 500, 500).Root.Children);
    }

    private static void AssertInside(RectD inner, RectD outer)
    {
        Assert.True(inner.X >= outer.X - Eps && inner.Y >= outer.Y - Eps && inner.Right <= outer.Right + Eps &&
                    inner.Bottom <= outer.Bottom + Eps, $"{inner} not inside {outer}");
    }

    private static void AssertNoOverlap(RectD[] rects)
    {
        for (int i = 0; i < rects.Length; i++)
            for (int j = i + 1; j < rects.Length; j++)
            {
                double w = Math.Min(rects[i].Right, rects[j].Right) - Math.Max(rects[i].X, rects[j].X);
                double h = Math.Min(rects[i].Bottom, rects[j].Bottom) - Math.Max(rects[i].Y, rects[j].Y);
                Assert.False(w > 1e-6 && h > 1e-6, $"{rects[i]} overlaps {rects[j]}");
            }
    }
}
