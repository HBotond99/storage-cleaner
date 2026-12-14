using StorageCleaner.Core.Scanning;

namespace StorageCleaner.Tests;

public sealed class ScannerTests : IDisposable
{
    private readonly Sandbox _sb = new();
    public void Dispose() => _sb.Dispose();

    private static FsNode Child(FsNode dir, string name) => dir.Children.Single(c => c.Name == name);

    [Fact]
    public void Aggregates_sizes_counts_and_sorts_largest_first()
    {
        _sb.File(1_000, "small.bin");
        _sb.File(50_000, "sub", "big.bin");
        _sb.File(20_000, "sub", "deeper", "mid.bin");
        _sb.Dir("empty");

        var r = Scanner.Scan(_sb.Root);

        Assert.True(r.IsComplete);
        Assert.Equal(71_000, r.Root.Size);
        Assert.Equal(3, r.Root.FileCount);
        Assert.Equal(3, r.Root.FolderCount); // sub, sub\deeper, empty
        Assert.True(r.Root.SizeOnDisk >= 71_000 - 4096); // small file may be MFT-resident
        Assert.Equal("sub", r.Root.Children[0].Name);
        var sub = Child(r.Root, "sub");
        Assert.Equal(70_000, sub.Size);
        Assert.Equal(sub.FullPath, Path.Join(_sb.Root, "sub"));
        Assert.Equal(Path.Join(_sb.Root, "sub", "deeper", "mid.bin"), Child(Child(sub, "deeper"), "mid.bin").FullPath);
        Assert.Equal(0, r.ErrorCount);
    }

    [Fact]
    public void Junction_loop_is_recorded_but_not_followed()
    {
        _sb.File(10_000, "a", "data.bin");
        _sb.Junction(_sb.P("a", "loop"), _sb.P("a"));            // a\loop -> a  (infinite loop if followed)
        _sb.Junction(_sb.P("toRoot"), _sb.Root);                 // root\toRoot -> root

        var r = Scanner.Scan(_sb.Root);

        Assert.True(r.IsComplete);
        var loop = Child(Child(r.Root, "a"), "loop");
        Assert.True(loop.Has(NodeFlags.LinkNotFollowed));
        Assert.Empty(loop.Children);
        Assert.Equal(0, loop.SizeOnDisk);
        Assert.True(Child(r.Root, "toRoot").Has(NodeFlags.LinkNotFollowed));
        Assert.Equal(10_000, r.Root.Size); // counted exactly once
    }

    [Fact]
    public void Junction_to_folder_outside_scan_root_is_not_followed()
    {
        _sb.File(500_000, "outside", "huge.bin");
        _sb.File(1_000, "scanme", "own.bin");
        _sb.Junction(_sb.P("scanme", "link"), _sb.P("outside"));

        var r = Scanner.Scan(_sb.P("scanme"));

        Assert.Equal(1_000, r.Root.Size);
        Assert.True(Child(r.Root, "link").Has(NodeFlags.LinkNotFollowed));
    }

    [Fact]
    public void Explicitly_chosen_root_may_itself_be_a_junction()
    {
        _sb.File(3_000, "real", "f.bin");
        _sb.Junction(_sb.P("alias"), _sb.P("real"));

        var r = Scanner.Scan(_sb.P("alias"));

        Assert.Equal(3_000, r.Root.Size);
        Assert.Equal(0, r.ErrorCount);
    }

    [Fact]
    public void Hard_links_are_counted_once()
    {
        var original = _sb.File(1_000_000, "x", "original.bin");
        _sb.HardLink(_sb.P("y", "link.bin").Also(p => Directory.CreateDirectory(Path.GetDirectoryName(p)!)), original);

        var r = Scanner.Scan(_sb.Root);

        Assert.True(r.HardLinksDeduplicated);
        Assert.Equal(1_000_000, r.Root.Size);
        Assert.Equal(2, r.Root.FileCount); // both names are listed
        var files = TreeQueries.EnumerateFiles(r.Root).ToList();
        Assert.Single(files, f => f.Has(NodeFlags.HardLinkDuplicate));
        Assert.Equal(files[0].FileId, files[1].FileId);
    }

    [Fact]
    public void Access_denied_folder_is_reported_not_silently_skipped()
    {
        _sb.File(2_000, "ok", "f.bin");
        var locked = _sb.Dir("locked");
        _sb.File(9_999, "locked", "secret.bin");
        _sb.DenyList(locked);

        var r = Scanner.Scan(_sb.Root);

        Assert.True(r.IsComplete);
        Assert.Equal(1, r.AccessDeniedCount);
        Assert.Equal(1, r.ErrorCount);
        var err = Assert.Single(r.Errors);
        Assert.Equal(locked, err.Path);
        Assert.Equal(5, err.Win32Error);
        Assert.True(Child(r.Root, "locked").Has(NodeFlags.AccessDenied));
        Assert.Equal(2_000, r.Root.Size);
    }

    [Fact]
    public void Paths_longer_than_MAX_PATH_are_scanned()
    {
        var parts = Enumerable.Range(0, 12).Select(i => new string((char)('a' + i), 40)).ToArray();
        _sb.File(4_321, [.. parts, "deep.bin"]);
        Assert.True(_sb.P(parts).Length > 300);

        var r = Scanner.Scan(_sb.Root);

        Assert.Equal(4_321, r.Root.Size);
        Assert.Equal(0, r.ErrorCount);
        var deep = TreeQueries.EnumerateFiles(r.Root).Single();
        Assert.Equal(_sb.P([.. parts, "deep.bin"]), deep.FullPath);
    }

    [Fact]
    public void Unicode_names_are_preserved()
    {
        _sb.File(10, "Ünïcødé 文件夹", "ファイル 😀.txt");

        var r = Scanner.Scan(_sb.Root);

        var f = TreeQueries.EnumerateFiles(r.Root).Single();
        Assert.Equal("ファイル 😀.txt", f.Name);
        Assert.True(File.Exists(f.FullPath));
    }

    [Fact]
    public void Matches_dotnet_enumeration_on_a_random_tree()
    {
        var rnd = new Random(42);
        long expectedBytes = 0;
        for (int d = 0; d < 40; d++)
        {
            string dir = Path.Join($"d{d % 7}", $"e{d}", d % 3 == 0 ? $"f{d}" : "");
            for (int f = 0; f < 10; f++)
            {
                int size = rnd.Next(0, 20_000);
                _sb.File(size, dir, $"file{f}.dat");
                expectedBytes += size;
            }
        }
        var expectedFiles = Directory.EnumerateFiles(_sb.Root, "*", SearchOption.AllDirectories).Count();
        var expectedDirs = Directory.EnumerateDirectories(_sb.Root, "*", SearchOption.AllDirectories).Count();
        var progress = new ScanProgress();

        var r = Scanner.Scan(_sb.Root, new ScanOptions { MaxParallelism = 8 }, progress);

        Assert.Equal(expectedFiles, r.Root.FileCount);
        Assert.Equal(expectedDirs, r.Root.FolderCount);
        Assert.Equal(expectedBytes, r.Root.Size);
        Assert.Equal(expectedFiles, progress.Files);
        Assert.Equal(expectedDirs, progress.Folders);
        Assert.Equal(r.Root.SizeOnDisk, progress.BytesOnDisk);
    }

    [Fact]
    public void Cancelled_scan_returns_partial_result_marked_incomplete()
    {
        _sb.File(100, "a", "f.bin");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var r = Scanner.Scan(_sb.Root, cancellationToken: cts.Token);

        Assert.False(r.IsComplete);
        Assert.True(r.Root.Has(NodeFlags.Incomplete));
    }

    [Fact]
    public async Task Pause_holds_workers_and_resume_completes()
    {
        for (int i = 0; i < 20; i++) _sb.File(100, $"d{i}", "f.bin");
        var gate = new PauseGate();
        gate.Pause();

        var task = Scanner.ScanAsync(_sb.Root, pause: gate, cancellationToken: TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(task.IsCompleted);

        gate.Resume();
        var r = await task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.True(r.IsComplete);
        Assert.Equal(20, r.Root.FileCount);
    }

    [Fact]
    public void Largest_files_query_returns_top_n_in_order()
    {
        _sb.File(5_000, "a.bin");
        _sb.File(90_000, "x", "b.bin");
        _sb.File(40_000, "x", "y", "c.bin");
        _sb.File(10, "d.bin");

        var r = Scanner.Scan(_sb.Root);
        var top = TreeQueries.LargestFiles(r.Root, 2);

        Assert.Equal(["b.bin", "c.bin"], top.Select(f => f.Name));
    }

    [Fact]
    public void Missing_root_throws()
    {
        Assert.Throws<DirectoryNotFoundException>(() => Scanner.Scan(_sb.P("nope")));
    }
}

internal static class TestExtensions
{
    public static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
