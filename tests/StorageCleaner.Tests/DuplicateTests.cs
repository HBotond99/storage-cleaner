using System.Security.Cryptography;
using StorageCleaner.Core.Deletion;
using StorageCleaner.Core.Duplicates;
using StorageCleaner.Core.Safety;
using StorageCleaner.Core.Scanning;

namespace StorageCleaner.Tests;

public sealed class DuplicateTests : IDisposable
{
    private readonly Sandbox _sb = new();
    private readonly SafetyPolicy _policy = SafetyPolicy.CreateDefault();
    private static CancellationToken CT => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        RecycleBinTestCleanup.PurgeItemsFrom(_sb.Root);
        _sb.Dispose();
    }

    private static byte[] Bytes(int n, int seed)
    {
        var b = new byte[n];
        new Random(seed).NextBytes(b);
        return b;
    }

    private string Put(byte[] data, params string[] parts)
    {
        var p = _sb.P(parts);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, data);
        return p;
    }

    private DuplicateScanResult Find(DuplicateOptions? options = null, HashCache? cache = null, KeepAdvisor? advisor = null,
        FsNode? scope = null, CancellationToken? ct = null)
    {
        scope ??= Scanner.Scan(_sb.Root).Root;
        var finder = new DuplicateFinder(_policy, cache ?? new HashCache(null), advisor ?? new KeepAdvisor([], []));
        return finder.Find(scope, options ?? new DuplicateOptions { MinSize = 1 }, null, ct ?? CT);
    }

    private static string[] Paths(DuplicateGroup g) => g.Copies.Select(c => c.Path).Order(StringComparer.OrdinalIgnoreCase).ToArray();

    [Fact]
    public void Finds_identical_files_and_rejects_lookalikes()
    {
        var a = Bytes(300_000, 1);
        var a1 = Put(a, "a1.bin");
        var a2 = Put(a, "x", "a2.bin");
        var a3 = Put(a, "y", "z", "a3.dat");
        var b = (byte[])a.Clone();
        b[150_000] ^= 0xFF; // same size, same start and end: only the full hash tells them apart
        Put(b, "b.bin");
        Put(Bytes(300_000, 2), "c.bin"); // same size, different start: dropped by the partial hash
        Put(Bytes(123_457, 3), "d.bin"); // unique size

        var r = Find();

        var g = Assert.Single(r.Groups);
        Assert.Equal(new[] { a1, a2, a3 }.Order(StringComparer.OrdinalIgnoreCase), Paths(g));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(a)), g.Hash);
        Assert.Equal(2 * g.Copies[0].SizeOnDisk, g.RecoverableBytes);
        Assert.Equal(6, r.CandidateFiles);
        Assert.Equal(5, r.SameSizeFiles);
        Assert.False(r.Cancelled);
        Assert.Empty(r.Unreadable);
        Assert.Empty(r.ChangedSinceScan);
        Assert.NotNull(g.Suggested); // ordinary folders: a suggestion is offered
    }

    [Fact]
    public void Small_files_are_compared_whole()
    {
        var s = Bytes(1000, 4);
        Put(s, "s1.txt");
        Put(s, "s2.txt");
        var t = (byte[])s.Clone();
        t[500] ^= 1;
        Put(t, "t.txt");

        var g = Assert.Single(Find().Groups);
        Assert.Equal(2, g.Copies.Count);
        Assert.DoesNotContain(g.Copies, c => c.Name == "t.txt");
    }

    [Fact]
    public void Minimum_size_and_category_filters_apply()
    {
        var small = Bytes(10_000, 5);
        Put(small, "small1.bin");
        Put(small, "small2.bin");
        var pic = Bytes(200_000, 6);
        Put(pic, "p1.jpg");
        Put(pic, "p2.jpg");
        var other = Bytes(200_001, 7);
        Put(other, "o1.bin");
        Put(other, "o2.bin");

        var bySize = Find(new DuplicateOptions { MinSize = 100_000 });
        Assert.Equal(2, bySize.Groups.Count);
        Assert.DoesNotContain(bySize.Groups, g => g.Copies[0].Name.StartsWith("small"));

        var images = Find(new DuplicateOptions { MinSize = 1, Category = FileCategory.Image });
        var g = Assert.Single(images.Groups);
        Assert.All(g.Copies, c => Assert.EndsWith(".jpg", c.Name));
    }

    [Fact]
    public void Hard_links_are_one_file_not_duplicates()
    {
        var data = Bytes(200_000, 8);
        var f = Put(data, "f.bin");
        _sb.HardLink(_sb.P("h.bin"), f);
        var lonely = Put(Bytes(150_000, 9), "lonely.bin");
        _sb.HardLink(_sb.P("lonely-link.bin"), lonely);

        var r = Find();
        Assert.Empty(r.Groups); // f/h is one physical file, lonely/lonely-link too

        var g = Put(data, "g.bin"); // now a real second copy
        r = Find();
        var group = Assert.Single(r.Groups);
        Assert.Equal(2, group.Copies.Count);
        Assert.Contains(group.Copies, c => c.Path == g && !c.HasOtherHardLinks);
        Assert.Contains(group.Copies, c => c.Path != g && c.HasOtherHardLinks);
        // Deleting the hard-linked copy frees nothing, so the most that can be freed is the separate copy.
        Assert.Equal(group.Copies.Single(c => c.Path == g).SizeOnDisk, group.RecoverableBytes);
    }

    [Fact]
    public void Files_changed_since_the_scan_are_reported_not_grouped()
    {
        var data = Bytes(200_000, 10);
        Put(data, "c1.bin");
        var c2 = Put(data, "c2.bin");
        var c3 = Put(data, "c3.bin");
        var scan = Scanner.Scan(_sb.Root);

        var changed = Bytes(200_000, 11);
        File.WriteAllBytes(c2, changed);
        File.SetLastWriteTimeUtc(c2, DateTime.UtcNow.AddMinutes(1));
        File.Delete(c3);

        var r = Find(scope: scan.Root);
        Assert.Empty(r.Groups);
        Assert.Contains(c2, r.ChangedSinceScan);
        Assert.Contains(c3, r.ChangedSinceScan);
    }

    [Fact]
    public void Hash_cache_avoids_reading_unchanged_files()
    {
        var cachePath = _sb.P("cache", "hashes.bin");
        var scope = _sb.Dir("data");
        var data = Bytes(400_000, 12);
        Put(data, "data", "k1.bin");
        var k2 = Put(data, "data", "k2.bin");
        FsNode Scope() => TreeEditor.FindByPath(Scanner.Scan(_sb.Root).Root, scope)!;

        var first = Find(cache: new HashCache(cachePath), scope: Scope());
        Assert.Single(first.Groups);
        Assert.True(first.BytesRead > 0);
        Assert.True(File.Exists(cachePath));

        var second = Find(cache: new HashCache(cachePath), scope: Scope());
        Assert.Single(second.Groups);
        Assert.Equal(0, second.BytesRead);
        Assert.Equal(4, second.CacheHits); // partial + full for each file
        Assert.Equal(first.Groups[0].Hash, second.Groups[0].Hash);

        File.SetLastWriteTimeUtc(k2, DateTime.UtcNow.AddMinutes(5)); // same content, new date: must be read again
        var third = Find(cache: new HashCache(cachePath), scope: Scope());
        Assert.Single(third.Groups);
        Assert.True(third.BytesRead > 0);
    }

    [Fact]
    public void Cached_hashes_are_not_trusted_for_files_changed_since_the_scan()
    {
        var cachePath = _sb.P("cache", "hashes.bin");
        var dir = _sb.Dir("data");
        var data = Bytes(400_000, 20);
        Put(data, "data", "m1.bin");
        Put(data, "data", "m2.bin");
        var m3 = Put(data, "data", "m3.bin");
        var scope = TreeEditor.FindByPath(Scanner.Scan(_sb.Root).Root, dir)!;
        Assert.Equal(3, Assert.Single(Find(cache: new HashCache(cachePath), scope: scope).Groups).Copies.Count);

        // Same (stale) scan, warm cache, but m3 is edited on disk: it must not be reported as identical.
        File.AppendAllText(m3, "edited");
        var r = Find(cache: new HashCache(cachePath), scope: scope);
        var g = Assert.Single(r.Groups);
        Assert.Equal(2, g.Copies.Count);
        Assert.DoesNotContain(g.Copies, c => c.Path == m3);
        Assert.Contains(m3, r.ChangedSinceScan);
    }

    [Fact]
    public void Cancelled_search_reports_only_verified_groups()
    {
        var data = Bytes(300_000, 13);
        Put(data, "q1.bin");
        Put(data, "q2.bin");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var r = Find(ct: cts.Token);
        Assert.True(r.Cancelled);
        Assert.Empty(r.Groups);
    }

    [Theory]
    [InlineData("photo (1).jpg", true)]
    [InlineData("photo - Copy.jpg", true)]
    [InlineData("photo - Copy (2).jpg", true)]
    [InlineData("Copy of photo.jpg", true)]
    [InlineData("photo - Másolat.jpg", true)]
    [InlineData("photo copy.jpg", true)]
    [InlineData("photo.jpg", false)]
    [InlineData("2024 (final) report.pdf", false)]
    [InlineData("copycat.mp3", false)]
    public void Recognises_copy_style_names(string name, bool expected) => Assert.Equal(expected, KeepAdvisor.LooksLikeCopy(name));

    [Fact]
    public void Suggests_the_copy_in_a_preferred_folder_then_the_original_name()
    {
        var advisor = new KeepAdvisor([(_sb.P("Docs"), "Documents")], [(_sb.P("Dl"), "Downloads")]);
        var d = Bytes(200_000, 14);
        var keep = Put(d, "Docs", "deeply", "nested", "folder", "report.bin");
        Put(d, "Dl", "report.bin");
        var e = Bytes(200_001, 15);
        var plain = Put(e, "n", "clip.bin");
        Put(e, "n", "clip (1).bin");

        var r = Find(advisor: advisor);
        Assert.Equal(2, r.Groups.Count);
        var g1 = r.Groups.Single(g => g.Size == 200_000);
        Assert.Equal(keep, g1.Suggested?.Path);
        Assert.Contains("Documents", g1.SuggestionReason);
        var g2 = r.Groups.Single(g => g.Size == 200_001);
        Assert.Equal(plain, g2.Suggested?.Path);
        Assert.Contains("doesn't look like a copy", g2.SuggestionReason);
        Assert.All(r.Groups, g => Assert.Null(g.Warning));
    }

    [Fact]
    public void Suggests_keeping_all_copies_when_one_is_in_an_application_folder()
    {
        _policy.AddCautionRoots([_sb.Dir("App")]);
        var d = Bytes(200_000, 16);
        Put(d, "App", "lib.dat");
        Put(d, "Mine", "lib.dat");

        var g = Assert.Single(Find().Groups);
        Assert.True(g.KeepAllSuggested);
        Assert.Null(g.Suggested);
        Assert.Contains("program or system folder", g.Warning);
        Assert.Single(g.Copies, c => c.InAppOrSystemArea);
    }

    // ---- The keep-one-copy invariant in the deletion engine ----------------------------------

    private (DeletionCandidate Delete, KeptCopy Kept) Dup(FsNode root, string delete, string keep)
    {
        var del = TreeEditor.FindByPath(root, delete)!;
        var kept = TreeEditor.FindByPath(root, keep)!;
        var k = new KeptCopy(kept.FullPath, kept.Size, kept.LastWriteFileTime);
        return (DeletionCandidate.FromNode(del) with { KeptCopies = [k] }, k);
    }

    [Fact]
    public void Plan_refuses_to_delete_every_copy()
    {
        var d = Bytes(100_000, 17);
        var a = Put(d, "a.bin");
        var b = Put(d, "b.bin");
        var root = Scanner.Scan(_sb.Root).Root;
        var (da, _) = Dup(root, a, b);
        var (db, _) = Dup(root, b, a);

        var plan = DeletionPlan.Create([da, db], _policy);
        Assert.True(plan.IsEmpty);
        Assert.Equal(2, plan.Blocked.Count);
        Assert.All(plan.Blocked, i => Assert.Contains("At least one copy is always kept", i.Verdict.Reason));

        var none = DeletionPlan.Create([DeletionCandidate.FromNode(TreeEditor.FindByPath(root, a)!) with { KeptCopies = [] }], _policy);
        Assert.True(none.IsEmpty);
    }

    [Fact]
    public void Plan_refuses_a_duplicate_whose_kept_copy_is_inside_a_deleted_folder()
    {
        var d = Bytes(100_000, 18);
        var a = Put(d, "a.bin");
        var b = Put(d, "folder", "b.bin");
        var root = Scanner.Scan(_sb.Root).Root;
        var (da, _) = Dup(root, a, b);
        var folder = DeletionCandidate.FromNode(TreeEditor.FindByPath(root, _sb.P("folder"))!);

        var plan = DeletionPlan.Create([da, folder], _policy);
        Assert.Single(plan.Items, i => i.Path == _sb.P("folder"));
        Assert.Single(plan.Blocked, i => i.Path == a);
    }

    [Fact]
    public async Task Deletes_a_duplicate_only_while_the_kept_copy_is_intact()
    {
        var d = Bytes(100_000, 19);
        var a = Put(d, "a.bin");
        var b = Put(d, "b.bin");
        var c = Put(d, "c.bin");
        var root = Scanner.Scan(_sb.Root).Root;
        var service = new DeletionService(_policy);

        // Kept copy changed after the duplicates were found: skipped, nothing deleted.
        var (da, _) = Dup(root, a, b);
        var plan = DeletionPlan.Create([da], _policy);
        File.AppendAllText(b, "changed");
        var report = await service.ExecuteAsync(plan, DeletionMode.Permanent, false, ct: CT);
        var r = Assert.Single(report.Results);
        Assert.Equal(DeletionOutcome.Skipped, r.Outcome);
        Assert.Contains("copies you chose to keep", r.Message);
        Assert.True(File.Exists(a));
        Assert.Equal(0, report.BytesFreed);

        // Kept copy intact: deleted, kept copy untouched.
        var (dc, _) = Dup(root, c, a);
        report = await service.ExecuteAsync(DeletionPlan.Create([dc], _policy), DeletionMode.Permanent, false, ct: CT);
        Assert.Equal(DeletionOutcome.Deleted, Assert.Single(report.Results).Outcome);
        Assert.False(File.Exists(c));
        Assert.True(File.Exists(a));

        // Kept copy deleted meanwhile: skipped.
        var (da2, _) = Dup(root, a, c);
        report = await service.ExecuteAsync(DeletionPlan.Create([da2], _policy), DeletionMode.Permanent, false, ct: CT);
        Assert.Equal(DeletionOutcome.Skipped, Assert.Single(report.Results).Outcome);
        Assert.True(File.Exists(a));
    }
}
