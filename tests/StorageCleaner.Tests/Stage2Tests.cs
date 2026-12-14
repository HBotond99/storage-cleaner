using StorageCleaner.Core.Platform;
using StorageCleaner.Core.Scanning;

namespace StorageCleaner.Tests;

public sealed class SearchTests : IDisposable
{
    private readonly Sandbox _sb = new();
    private readonly ScanResult _r;

    public SearchTests()
    {
        _sb.File(300_000, "Videos", "holiday.mp4");
        _sb.File(120_000, "Videos", "clip.MKV");
        _sb.File(50_000, "Downloads", "ubuntu.iso");
        _sb.File(40_000, "Downloads", "setup.exe");
        _sb.File(8_000, "Docs", "report.pdf");
        _sb.File(9_000, "Docs", "cache", "data.tmp");
        _sb.File(7_000, "Projects", "cache", "x.bin");
        _r = Scanner.Scan(_sb.Root);
    }

    public void Dispose() => _sb.Dispose();

    private static string[] Names(SearchResults s) => s.Items.Select(i => i.Name).ToArray();

    [Fact]
    public void Plain_text_matches_anywhere_in_name_case_insensitive()
        => Assert.Equal(["holiday.mp4"], Names(TreeSearch.Find(_r.Root, new SearchCriteria { Name = "HOLI" }, 100)));

    [Fact]
    public void Wildcards_work()
        => Assert.Equal(["clip.MKV"], Names(TreeSearch.Find(_r.Root, new SearchCriteria { Name = "*.mkv" }, 100)));

    [Fact]
    public void Name_search_also_returns_folders_largest_first()
    {
        var s = TreeSearch.Find(_r.Root, new SearchCriteria { Name = "cache" }, 100);
        Assert.Equal(2, s.MatchCount);
        Assert.All(s.Items, i => Assert.True(i.IsDirectory));
        Assert.Equal(Path.Join(_sb.Root, "Docs", "cache"), s.Items[0].FullPath);
    }

    [Fact]
    public void Category_filter()
    {
        Assert.Equal(["holiday.mp4", "clip.MKV"], Names(TreeSearch.Find(_r.Root, new SearchCriteria { Category = FileCategory.Video }, 100)));
        Assert.Equal(["ubuntu.iso"], Names(TreeSearch.Find(_r.Root, new SearchCriteria { Category = FileCategory.Archive }, 100)));
        var folders = TreeSearch.Find(_r.Root, new SearchCriteria { Category = FileCategory.Folder }, 100);
        Assert.All(folders.Items, i => Assert.True(i.IsDirectory));
        Assert.Equal(6, folders.MatchCount);
    }

    [Fact]
    public void Size_and_location_filters()
    {
        var big = TreeSearch.Find(_r.Root, new SearchCriteria { MinSize = 100_000 }, 100);
        Assert.Equal(["holiday.mp4", "clip.MKV"], Names(big));
        var inDownloads = TreeSearch.Find(_r.Root, new SearchCriteria { Location = "downloads" }, 100);
        Assert.Equal(["ubuntu.iso", "setup.exe"], Names(inDownloads));
        Assert.True(inDownloads.MatchingFileBytes >= 90_000);
    }

    [Fact]
    public void Modified_before_filter()
    {
        var old = _sb.P("Docs", "report.pdf");
        File.SetLastWriteTimeUtc(old, new DateTime(2015, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var r = Scanner.Scan(_sb.Root);
        var s = TreeSearch.Find(r.Root, new SearchCriteria { ModifiedBefore = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc) }, 100);
        Assert.Equal(["report.pdf"], Names(s));
    }

    [Fact]
    public void Results_are_capped_but_counted()
    {
        var s = TreeSearch.Find(_r.Root, new SearchCriteria { MinSize = 1 }, 3);
        Assert.Equal(3, s.Items.Count);
        Assert.Equal(7, s.MatchCount);
        Assert.True(s.Truncated);
        Assert.Equal("holiday.mp4", s.Items[0].Name);
    }

    [Fact]
    public void Categories_by_extension()
    {
        Assert.Equal(FileCategory.Video, FileCategories.OfExtension(".MP4"));
        Assert.Equal(FileCategory.Archive, FileCategories.OfExtension(".vhdx"));
        Assert.Equal(FileCategory.Program, FileCategories.OfExtension(".dll"));
        Assert.Equal(FileCategory.Other, FileCategories.OfExtension(".weird"));
        Assert.Equal(FileCategory.Other, FileCategories.OfExtension(""));
    }
}

public sealed class CacheAndEditorTests : IDisposable
{
    private readonly Sandbox _sb = new();
    public void Dispose() => _sb.Dispose();

    [Fact]
    public void Cache_round_trip_preserves_tree_and_metadata()
    {
        _sb.File(12_345, "a", "one.bin");
        _sb.File(5, "a", "b", "two 文件.txt");
        _sb.File(999, "a", "b", "one.bin"); // repeated name exercises the name table
        _sb.Junction(_sb.P("link"), _sb.P("a"));
        var locked = _sb.Dir("locked");
        _sb.DenyList(locked);
        var original = Scanner.Scan(_sb.Root);

        var file = ScanCache.Save(original, _sb.P("cache"));
        var loaded = ScanCache.Load(file);

        Assert.Equal(original.RootPath, loaded.RootPath);
        Assert.Equal(original.ErrorCount, loaded.ErrorCount);
        Assert.Equal(original.Errors.Single().Path, loaded.Errors.Single().Path);
        Assert.Equal(original.IsComplete, loaded.IsComplete);
        var a = TreeQueries.EnumerateAll(original.Root).Select(Describe).ToList();
        var b = TreeQueries.EnumerateAll(loaded.Root).Select(Describe).ToList();
        Assert.Equal(a, b);
        Assert.Equal(original.Root.Size, loaded.Root.Size);
    }

    private static string Describe(FsNode n) =>
        $"{n.FullPath}|{n.Flags}|{n.Attributes}|{n.ReparseTag}|{n.Size}|{n.SizeOnDisk}|{n.LastWriteFileTime}|{n.FileId}|{n.FileCount}|{n.FolderCount}";

    [Fact]
    public void Corrupt_cache_is_rejected_and_skipped()
    {
        var dir = _sb.Dir("cache");
        File.WriteAllBytes(Path.Join(dir, "bad.scan"), [1, 2, 3, 4, 5]);
        Assert.Null(ScanCache.TryLoadLatest(dir));
    }

    [Fact]
    public void Latest_cache_is_loaded()
    {
        _sb.File(10, "x", "f.bin");
        var dir = _sb.P("cache");
        ScanCache.Save(Scanner.Scan(_sb.P("x")), dir);
        var loaded = ScanCache.TryLoadLatest(dir);
        Assert.NotNull(loaded);
        Assert.Equal(_sb.P("x"), loaded!.RootPath);
    }

    [Fact]
    public void Rescanned_folder_is_grafted_and_ancestors_updated()
    {
        _sb.File(1_000, "a", "b", "old.bin");
        _sb.File(500, "a", "keep.bin");
        var r = Scanner.Scan(_sb.Root);
        var b = TreeEditor.FindByPath(r.Root, _sb.P("a", "b"))!;
        Assert.Equal(1_500, r.Root.Size);

        File.Delete(_sb.P("a", "b", "old.bin"));
        _sb.File(7_000, "a", "b", "new.bin");
        var fresh = Scanner.Scan(_sb.P("a", "b"));
        TreeEditor.ReplaceContents(b, fresh.Root);

        Assert.Equal(["new.bin"], b.Children.Select(c => c.Name));
        Assert.Same(b, b.Children[0].Parent);
        Assert.Equal(7_000, b.Size);
        Assert.Equal(7_500, r.Root.Size);
        Assert.Equal(2, r.Root.FileCount);
        Assert.Equal("b", TreeEditor.FindByPath(r.Root, _sb.P("a"))!.Children[0].Name); // re-sorted: b is now largest
    }

    [Fact]
    public void Removing_a_node_updates_totals()
    {
        _sb.File(4_000, "a", "x.bin");
        _sb.File(1_000, "a", "y.bin");
        var r = Scanner.Scan(_sb.Root);
        var x = TreeEditor.FindByPath(r.Root, _sb.P("a", "x.bin"))!;

        Assert.True(TreeEditor.Remove(x));

        Assert.Equal(1_000, r.Root.Size);
        Assert.Equal(1, r.Root.FileCount);
        Assert.Null(TreeEditor.FindByPath(r.Root, _sb.P("a", "x.bin")));
        Assert.False(TreeEditor.Remove(r.Root));
    }

    [Fact]
    public void Files_carry_ids_and_folders_carry_counts()
    {
        _sb.File(10, "d", "f.bin");
        var r = Scanner.Scan(_sb.Root);
        var d = TreeEditor.FindByPath(r.Root, _sb.P("d"))!;
        var f = d.Children[0];
        Assert.NotEqual(0, f.FileId);
        Assert.Equal(0, f.FileCount);
        Assert.Equal(1, d.FileCount);
        Assert.Equal(0, d.FileId);
    }

    [Theory]
    [InlineData("Google Drive", "Google Drive")]
    [InlineData("OneDrive - Contoso", "OneDrive")]
    [InlineData("Windows", null)]
    [InlineData("", null)]
    public void Cloud_drive_detection(string label, string? expected)
        => Assert.Equal(expected, DriveService.DetectCloudProvider(label));

    [Fact]
    public void Shell_type_names_come_from_windows()
    {
        Assert.False(string.IsNullOrWhiteSpace(ShellFileTypes.TypeNameFor("x", isDirectory: true)));
        Assert.False(string.IsNullOrWhiteSpace(ShellFileTypes.TypeNameFor("a.txt", false)));
        Assert.StartsWith("QQQZZZ", ShellFileTypes.TypeNameFor("a.qqqzzz", false), StringComparison.OrdinalIgnoreCase); // localized suffix
    }
}

