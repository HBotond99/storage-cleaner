using StorageCleaner.Core.Cleanup;
using StorageCleaner.Core.Deletion;
using StorageCleaner.Core.Duplicates;
using StorageCleaner.Core.Safety;
using StorageCleaner.Core.Scanning;
using StorageCleaner.Core.Settings;

namespace StorageCleaner.Tests;

public sealed class PolishTests : IDisposable
{
    private readonly Sandbox _sb = new();
    private static CancellationToken CT => TestContext.Current.CancellationToken;

    public void Dispose() => _sb.Dispose();

    // ---- Settings -----------------------------------------------------------------------------

    [Fact]
    public void Settings_round_trip_and_missing_file_gives_defaults()
    {
        string path = _sb.P("settings.json");
        var (fresh, error) = AppSettings.Load(path);
        Assert.Null(error);
        Assert.Equal(DeletionMode.RecycleBin, fresh.DefaultDeletionMode);
        Assert.Equal(AppSettings.DefaultLargeItemBytes, fresh.LargeItemBytes);

        fresh.DefaultDeletionMode = DeletionMode.Permanent;
        fresh.LargeItemBytes = 5L << 30;
        fresh.ProtectedFolders = [_sb.P("Keep") + "\\", _sb.P("keep"), "  "];
        fresh.Save(path);

        var (loaded, error2) = AppSettings.Load(path);
        Assert.Null(error2);
        Assert.Equal(DeletionMode.Permanent, loaded.DefaultDeletionMode);
        Assert.Equal(5L << 30, loaded.LargeItemBytes);
        Assert.Single(loaded.ProtectedFolders); // normalized, de-duplicated, blanks dropped
        Assert.Contains("\"Permanent\"", File.ReadAllText(path));
    }

    [Fact]
    public void Corrupt_settings_fall_back_to_defaults_with_a_message()
    {
        string path = _sb.P("settings.json");
        File.WriteAllText(path, "{ not json");
        var (s, error) = AppSettings.Load(path);
        Assert.NotNull(error);
        Assert.Equal(DeletionMode.RecycleBin, s.DefaultDeletionMode);
    }

    [Fact]
    public void Out_of_range_values_are_clamped()
    {
        var s = new AppSettings { LargeItemBytes = -5, LargeItemShare = 7, TempMinAgeDays = -1, DefaultDeletionMode = (DeletionMode)42 };
        s.Sanitize();
        Assert.Equal(1L << 20, s.LargeItemBytes);
        Assert.Equal(1.0, s.LargeItemShare);
        Assert.Equal(0, s.TempMinAgeDays);
        Assert.Equal(DeletionMode.RecycleBin, s.DefaultDeletionMode);
    }

    // ---- Protected folders --------------------------------------------------------------------

    [Fact]
    public void Protected_folders_and_folders_containing_them_are_blocked()
    {
        var policy = SafetyPolicy.CreateDefault();
        string keep = _sb.Dir("Projects", "Important");
        string file = _sb.File(1000, "Projects", "Important", "a.txt");
        string sibling = _sb.File(1000, "Projects", "other.txt");
        Assert.Equal(SafetyLevel.Normal, policy.Evaluate(file, false).Level);

        policy.SetUserProtectedFolders([keep]);
        Assert.Equal(SafetyLevel.Blocked, policy.Evaluate(file, false).Level);
        Assert.Equal(SafetyLevel.Blocked, policy.Evaluate(keep, true).Level);
        var parent = policy.Evaluate(_sb.P("Projects"), true);
        Assert.Equal(SafetyLevel.Blocked, parent.Level);
        Assert.Contains("protected in Settings", parent.Reason);
        Assert.Equal(SafetyLevel.Normal, policy.Evaluate(sibling, false).Level);
        Assert.True(policy.IsApplicationOrSystemArea(file)); // duplicates there are always kept

        // The deletion plan refuses it as well.
        var plan = DeletionPlan.Create([new DeletionCandidate { Path = file, IsDirectory = false, Size = 1000 }], policy);
        Assert.Empty(plan.Items);
        Assert.Single(plan.Blocked);

        policy.SetUserProtectedFolders([]);
        Assert.Equal(SafetyLevel.Normal, policy.Evaluate(file, false).Level);
    }

    // ---- Temp cleanup -------------------------------------------------------------------------

    private void Age(string path, TimeSpan age)
    {
        var t = DateTime.UtcNow - age;
        if (Directory.Exists(path)) Directory.SetLastWriteTimeUtc(path, t);
        else File.SetLastWriteTimeUtc(path, t);
    }

    [Fact]
    public void Temp_items_are_offered_only_when_nothing_inside_changed_recently()
    {
        var old = TimeSpan.FromDays(10);
        Age(_sb.File(100_000, "Temp", "old.log"), old);
        Age(_sb.File(200_000, "Temp", "OldDir", "x.bin"), old);
        Age(_sb.P("Temp", "OldDir"), old);
        _sb.File(300_000, "Temp", "new.tmp");
        // A folder that looks old but has a recently written file deep inside.
        Age(_sb.File(50_000, "Temp", "Mixed", "a.bin"), old);
        _sb.File(50_000, "Temp", "Mixed", "sub", "fresh.bin");
        Age(_sb.P("Temp", "Mixed", "sub"), old);
        Age(_sb.P("Temp", "Mixed"), old);

        var report = TempCleanup.Analyze(_sb.P("Temp"), minAgeDays: 2, DateTime.UtcNow, CT);
        Assert.Equal(["OldDir", "old.log"], report.OldItems.Select(n => n.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(2, report.RecentCount);
        Assert.True(report.OldBytes >= 300_000);
        Assert.True(report.RecentBytes >= 400_000);
        Assert.Equal(report.TotalBytes, report.OldBytes + report.RecentBytes);

        var all = TempCleanup.Analyze(_sb.P("Temp"), minAgeDays: 0, DateTime.UtcNow.AddMinutes(1), CT);
        Assert.Equal(4, all.OldItems.Count);
    }

    [Fact]
    public void Temp_candidates_map_to_the_main_scan_when_it_covers_them()
    {
        Age(_sb.File(100_000, "Temp", "old.log"), TimeSpan.FromDays(10));
        var report = TempCleanup.Analyze(_sb.P("Temp"), 2, DateTime.UtcNow, CT);

        var main = Scanner.Scan(_sb.Root, cancellationToken: CT).Root;
        var mapped = Assert.Single(TempCleanup.Candidates(report, main));
        Assert.Same(TreeEditor.FindByPath(main, _sb.P("Temp", "old.log")), mapped.Tag);
        Assert.Equal(_sb.P("Temp", "old.log"), mapped.Path);

        var elsewhere = Scanner.Scan(_sb.Dir("Other"), cancellationToken: CT).Root;
        Assert.Null(Assert.Single(TempCleanup.Candidates(report, elsewhere)).Tag);
        Assert.Null(Assert.Single(TempCleanup.Candidates(report, null)).Tag);
    }

    // ---- Hash cache ---------------------------------------------------------------------------

    [Fact]
    public void Clearing_the_hash_cache_removes_entries_and_the_file()
    {
        string path = _sb.P("hashes.bin");
        var cache = new HashCache(path);
        cache.SetFull(new HashCache.Key(1, 2, 3, 4), new byte[HashCache.HashLength]);
        cache.Save();
        Assert.True(File.Exists(path));
        cache.Clear();
        Assert.Equal(0, cache.Count);
        Assert.False(File.Exists(path));
        Assert.Equal(0, new HashCache(path).Count);
    }
}
