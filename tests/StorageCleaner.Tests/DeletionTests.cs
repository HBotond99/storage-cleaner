using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using StorageCleaner.Core.Deletion;
using StorageCleaner.Core.Safety;
using StorageCleaner.Core.Scanning;

namespace StorageCleaner.Tests;

public sealed class DeletionTests : IDisposable
{
    private readonly Sandbox _sb = new();
    private readonly SafetyPolicy _policy = SafetyPolicy.CreateDefault();

    public void Dispose()
    {
        RecycleBinTestCleanup.PurgeItemsFrom(_sb.Root);
        _sb.Dispose();
    }

    private (ScanResult Scan, DeletionPlan Plan) PlanFor(params string[] relativePaths)
    {
        var scan = Scanner.Scan(_sb.Root);
        var nodes = relativePaths.Select(r => TreeEditor.FindByPath(scan.Root, _sb.P(r)) ?? throw new Exception($"missing {r}"));
        return (scan, DeletionPlan.Create(nodes.Select(DeletionCandidate.FromNode), _policy));
    }

    private Task<DeletionReport> Run(DeletionPlan plan, DeletionMode mode, bool ack = false)
        => new DeletionService(_policy).ExecuteAsync(plan, mode, ack, ct: TestContext.Current.CancellationToken);

    // ---- Planning ----------------------------------------------------------------------------

    [Fact]
    public void Plan_drops_items_inside_selected_folders_and_duplicates()
    {
        _sb.File(1000, "a", "x.bin");
        _sb.File(2000, "a", "b", "y.bin");
        _sb.File(500, "c.bin");
        var (_, plan) = PlanFor("a", "a\\b\\y.bin", "a\\b", "c.bin", "c.bin");

        Assert.Equal([_sb.P("a"), _sb.P("c.bin")], plan.Items.Select(i => i.Path).Order());
        Assert.True(plan.ExpectedBytes >= 3000);
    }

    [Fact]
    public void Plan_separates_blocked_items_with_reasons()
    {
        _sb.File(10, "ok.bin");
        var plan = DeletionPlan.Create(
        [
            new DeletionCandidate { Path = _sb.P("ok.bin"), IsDirectory = false },
            new DeletionCandidate { Path = Environment.GetFolderPath(Environment.SpecialFolder.Windows), IsDirectory = true },
            new DeletionCandidate { Path = @"C:\", IsDirectory = true },
        ], _policy);

        Assert.Single(plan.Items);
        Assert.Equal(2, plan.Blocked.Count);
        Assert.All(plan.Blocked, b => Assert.False(string.IsNullOrWhiteSpace(b.Verdict.Reason)));
    }

    [Fact]
    public async Task Caution_items_cannot_run_without_acknowledgement()
    {
        _sb.File(10, "tool.exe");
        var scan = Scanner.Scan(_sb.Root);
        // The sandbox is in Temp (always Normal); pretend it isn't so the .exe rule applies.
        var cautious = new SafetyPolicy(_policy.Locations with { UserTemp = @"C:\NoSuchTempFolder" });
        var plan = DeletionPlan.Create([DeletionCandidate.FromNode(TreeEditor.FindByPath(scan.Root, _sb.P("tool.exe"))!)], cautious);
        Assert.True(plan.RequiresAcknowledgement);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(plan, DeletionMode.Permanent, ack: false));
        Assert.True(File.Exists(_sb.P("tool.exe")));

        var report = await Run(plan, DeletionMode.Permanent, ack: true);
        Assert.Equal(DeletionOutcome.Deleted, report.Results.Single().Outcome);
    }

    [Fact]
    public async Task Blocked_items_are_never_executed_even_if_injected()
    {
        // Simulate a plan whose item became protected between planning and execution: re-validation must refuse it.
        var plan = DeletionPlan.Create([new DeletionCandidate { Path = _sb.P("x.txt"), IsDirectory = false }], _policy);
        Assert.Empty(plan.Blocked);
        _sb.File(5, "x.txt");
        var strict = new SafetyPolicy(_policy.Locations with { ApplicationDir = _sb.Root }); // sandbox now "is the app"
        var report = await new DeletionService(strict).ExecuteAsync(plan, DeletionMode.Permanent, false, ct: TestContext.Current.CancellationToken);

        Assert.Equal(DeletionOutcome.Skipped, report.Results.Single().Outcome);
        Assert.True(File.Exists(_sb.P("x.txt")));
    }

    // ---- Permanent deletion -----------------------------------------------------------------

    [Fact]
    public async Task Permanent_delete_of_file_frees_its_size()
    {
        _sb.File(200_000, "big.bin");
        var (_, plan) = PlanFor("big.bin");

        var report = await Run(plan, DeletionMode.Permanent);

        var r = report.Results.Single();
        Assert.Equal(DeletionOutcome.Deleted, r.Outcome);
        Assert.True(r.GoneFromDisk);
        Assert.False(File.Exists(_sb.P("big.bin")));
        Assert.True(r.BytesFreed >= 200_000);
        Assert.Equal(0, report.BytesRecycled);
    }

    [Fact]
    public async Task Permanent_delete_of_folder_never_follows_junctions()
    {
        var precious = _sb.File(50_000, "outside", "precious.bin");
        _sb.File(1_000, "victim", "a.bin");
        _sb.File(1_000, "victim", "sub", "b.bin");
        _sb.Junction(_sb.P("victim", "link-to-outside"), _sb.P("outside"));
        _sb.Junction(_sb.P("victim", "sub", "link-to-root"), _sb.Root);
        var (_, plan) = PlanFor("victim");

        var report = await Run(plan, DeletionMode.Permanent);

        Assert.Equal(DeletionOutcome.Deleted, report.Results.Single().Outcome);
        Assert.False(Directory.Exists(_sb.P("victim")));
        Assert.True(File.Exists(precious), "the junction target must be untouched");
        Assert.True(Directory.Exists(_sb.P("outside")));
    }

    [Fact]
    public async Task Deleting_a_selected_link_removes_only_the_link()
    {
        var precious = _sb.File(5_000, "target", "keep.bin");
        _sb.Junction(_sb.P("alias"), _sb.P("target"));
        var (_, plan) = PlanFor("alias");
        Assert.Equal(0, plan.ExpectedBytes);

        var report = await Run(plan, DeletionMode.Permanent);

        Assert.Equal(DeletionOutcome.Deleted, report.Results.Single().Outcome);
        Assert.Equal(0, report.BytesFreed);
        Assert.False(Directory.Exists(_sb.P("alias")));
        Assert.True(File.Exists(precious));
    }

    [Fact]
    public async Task Read_only_files_and_long_paths_are_deleted()
    {
        var parts = Enumerable.Range(0, 10).Select(i => new string((char)('k' + i), 30)).ToArray();
        var deep = _sb.File(3_000, ["deep", .. parts, "f.bin"]);
        File.SetAttributes(deep, FileAttributes.ReadOnly);
        _sb.File(10, "deep", "ro.txt").Also(p => File.SetAttributes(p, FileAttributes.ReadOnly));
        var (_, plan) = PlanFor("deep");

        var report = await Run(plan, DeletionMode.Permanent);

        Assert.Equal(DeletionOutcome.Deleted, report.Results.Single().Outcome);
        Assert.False(Directory.Exists(_sb.P("deep")));
    }

    [Fact]
    public async Task Locked_file_is_reported_with_the_process_holding_it()
    {
        _sb.File(1_000, "folder", "free.bin");
        var locked = _sb.File(1_000, "folder", "locked.bin");
        var (_, plan) = PlanFor("folder");

        DeletionReport report;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            report = await Run(plan, DeletionMode.Permanent);

        var r = report.Results.Single();
        Assert.Equal(DeletionOutcome.PartiallyDeleted, r.Outcome);
        Assert.True(r.IsLocked);
        Assert.False(File.Exists(_sb.P("folder", "free.bin")));
        Assert.True(File.Exists(locked));
        Assert.Contains(r.Failures, f => f.Path == locked);
        Assert.Contains(r.LockingProcesses, p => p.Contains($"PID {Environment.ProcessId}"));
        Assert.Contains("In use by", r.Message);
    }

    [Fact]
    public async Task File_changed_since_scan_is_skipped()
    {
        var f = _sb.File(1_000, "changing.bin");
        var (_, plan) = PlanFor("changing.bin");
        File.AppendAllText(f, "more data");

        var report = await Run(plan, DeletionMode.Permanent);

        Assert.Equal(DeletionOutcome.Skipped, report.Results.Single().Outcome);
        Assert.True(File.Exists(f));
    }

    [Fact]
    public async Task Folder_replaced_by_junction_after_planning_is_not_followed()
    {
        _sb.File(1_000, "dir", "a.bin");
        var precious = _sb.File(9_000, "elsewhere", "precious.bin");
        var (_, plan) = PlanFor("dir");
        // Attack: swap the confirmed folder for a link to somewhere else.
        Directory.Delete(_sb.P("dir"), recursive: true);
        _sb.Junction(_sb.P("dir"), _sb.P("elsewhere"));

        var report = await Run(plan, DeletionMode.Permanent);

        Assert.Equal(DeletionOutcome.Skipped, report.Results.Single().Outcome);
        Assert.True(File.Exists(precious));
    }

    [Fact]
    public async Task Parent_swapped_for_junction_after_planning_is_detected()
    {
        _sb.File(1_000, "p", "child.bin");
        var precious = _sb.File(1_000, "other", "child.bin"); // same name in the link target
        var (_, plan) = PlanFor("p\\child.bin");
        // Swap the parent for a link to a folder holding a same-named, same-size file.
        File.SetLastWriteTimeUtc(precious, File.GetLastWriteTimeUtc(_sb.P("p", "child.bin")));
        Directory.Delete(_sb.P("p"), recursive: true);
        _sb.Junction(_sb.P("p"), _sb.P("other"));

        var report = await Run(plan, DeletionMode.Permanent);

        Assert.Equal(DeletionOutcome.Skipped, report.Results.Single().Outcome);
        Assert.Contains("different location", report.Results.Single().Message);
        Assert.True(File.Exists(precious));
    }

    [Fact]
    public async Task Already_deleted_item_is_skipped_not_counted()
    {
        var f = _sb.File(1_000, "gone.bin");
        var (_, plan) = PlanFor("gone.bin");
        File.Delete(f);

        var report = await Run(plan, DeletionMode.Permanent);

        Assert.Equal(DeletionOutcome.Skipped, report.Results.Single().Outcome);
        Assert.Equal(0, report.BytesFreed);
    }

    [Fact]
    public async Task Extra_hard_link_frees_nothing()
    {
        var original = _sb.File(100_000, "orig.bin");
        _sb.HardLink(_sb.P("second.bin"), original);
        var (_, plan) = PlanFor("second.bin");

        var report = await Run(plan, DeletionMode.Permanent);

        var r = report.Results.Single();
        Assert.Equal(DeletionOutcome.Deleted, r.Outcome);
        Assert.Equal(0, r.BytesFreed);
        Assert.True(File.Exists(original));
    }

    // ---- Recycle Bin -------------------------------------------------------------------------

    [Fact]
    public async Task Recycle_moves_file_and_folder_to_recycle_bin()
    {
        _sb.File(4_000, "r.bin");
        _sb.File(1_000, "rdir", "inner.txt");
        var (_, plan) = PlanFor("r.bin", "rdir");

        var report = await Run(plan, DeletionMode.RecycleBin);

        Assert.All(report.Results, r => Assert.Equal(DeletionOutcome.Recycled, r.Outcome));
        Assert.False(File.Exists(_sb.P("r.bin")));
        Assert.False(Directory.Exists(_sb.P("rdir")));
        Assert.Equal(0, report.BytesFreed);           // nothing is freed until the bin is emptied
        Assert.True(report.BytesRecycled >= 4_000);
        Assert.True(RecycleBinTestCleanup.CountItemsFrom(_sb.Root) >= 2, "items should be in the Recycle Bin");
    }

    [Fact]
    public async Task Recycle_of_locked_file_fails_and_names_the_process()
    {
        var f = _sb.File(1_000, "inuse.bin");
        var (_, plan) = PlanFor("inuse.bin");

        DeletionReport report;
        using (new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.None))
            report = await Run(plan, DeletionMode.RecycleBin);

        var r = report.Results.Single();
        Assert.Equal(DeletionOutcome.Failed, r.Outcome);
        Assert.True(File.Exists(f));
        Assert.Contains(r.LockingProcesses, p => p.Contains($"PID {Environment.ProcessId}"));
    }

    [Fact]
    public async Task Recycle_never_silently_becomes_permanent_delete()
    {
        // A SUBST drive has no Recycle Bin: Windows would delete permanently. The app must refuse instead.
        _sb.File(2_000, "subst", "keep.bin");
        using var subst = SubstDrive.TryCreate(_sb.P("subst"));
        Assert.SkipWhen(subst is null, "No free drive letter for SUBST");
        string path = Path.Join(subst!.Root, "keep.bin");
        var plan = DeletionPlan.Create([new DeletionCandidate { Path = path, IsDirectory = false }], _policy);

        var report = await Run(plan, DeletionMode.RecycleBin);

        var r = report.Results.Single();
        Assert.True(File.Exists(_sb.P("subst", "keep.bin")), $"file must survive; outcome {r.Outcome}: {r.Message}");
        Assert.Equal(DeletionOutcome.NotRecycled, r.Outcome);
    }

    // ---- Logs & bin info ---------------------------------------------------------------------

    [Fact]
    public async Task Activity_log_records_real_outcomes()
    {
        _sb.File(1_000, "logme.bin");
        var (_, plan) = PlanFor("logme.bin");
        var report = await Run(plan, DeletionMode.Permanent);
        var log = new ActivityLog(_sb.P("log", "activity.jsonl"));

        log.Record(report);
        log.Append([new ActivityEntry { TimeUtc = DateTime.UtcNow, Operation = "Recycle", Path = "x", Outcome = "Failed" }]);
        File.AppendAllText(log.File, "not json\n");

        var entries = log.ReadRecent();
        Assert.Equal(2, entries.Count);
        Assert.Equal("Failed", entries[0].Outcome);
        Assert.Equal("Deleted", entries[1].Outcome);
        Assert.Equal(_sb.P("logme.bin"), entries[1].Path);
        Assert.True(entries[1].BytesFreed > 0);
    }

    [Fact]
    public void Recycle_bin_can_be_queried()
    {
        var info = RecycleBin.Query();
        Assert.True(info.Bytes >= 0 && info.Items >= 0);
    }
}

/// <summary>Maps a free drive letter to a folder with SUBST for the duration of a test.</summary>
internal sealed class SubstDrive : IDisposable
{
    public string Root { get; }
    private SubstDrive(string root) => Root = root;

    public static SubstDrive? TryCreate(string folder)
    {
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        foreach (char c in "ZYXWVUTSRQPONMLK")
        {
            if (used.Contains(c)) continue;
            var p = Process.Start(new ProcessStartInfo("subst.exe", $"{c}: \"{folder}\"") { CreateNoWindow = true, UseShellExecute = false })!;
            p.WaitForExit();
            if (p.ExitCode == 0) return new SubstDrive($"{c}:\\");
        }
        return null;
    }

    public void Dispose()
    {
        var p = Process.Start(new ProcessStartInfo("subst.exe", $"{Root[..2]} /D") { CreateNoWindow = true, UseShellExecute = false })!;
        p.WaitForExit();
    }
}

/// <summary>
/// Removes from the current user's Recycle Bin only the items that tests recycled out of a given sandbox,
/// identified by the original path stored in each $I metadata file.
/// </summary>
internal static class RecycleBinTestCleanup
{
    private static IEnumerable<(string IFile, string RFile, string OriginalPath)> ItemsFrom(string sandboxRoot)
    {
        var sid = WindowsIdentity.GetCurrent().User!.Value;
        var bin = Path.Join(Path.GetPathRoot(sandboxRoot)!, "$Recycle.Bin", sid);
        if (!Directory.Exists(bin)) yield break;
        foreach (var iFile in Directory.EnumerateFiles(bin, "$I*"))
        {
            string? original = null;
            try
            {
                var bytes = File.ReadAllBytes(iFile);
                long version = BitConverter.ToInt64(bytes, 0);
                original = version == 2
                    ? Encoding.Unicode.GetString(bytes, 28, BitConverter.ToInt32(bytes, 24) * 2).TrimEnd('\0')
                    : Encoding.Unicode.GetString(bytes, 24, Math.Min(520, bytes.Length - 24)).Split('\0')[0];
            }
            catch (IOException) { }
            if (original is not null && original.StartsWith(sandboxRoot, StringComparison.OrdinalIgnoreCase))
                yield return (iFile, Path.Join(bin, "$R" + Path.GetFileName(iFile)[2..]), original);
        }
    }

    public static int CountItemsFrom(string sandboxRoot) => ItemsFrom(sandboxRoot).Count();

    public static void PurgeItemsFrom(string sandboxRoot)
    {
        foreach (var (iFile, rFile, _) in ItemsFrom(sandboxRoot).ToList())
        {
            try
            {
                if (Directory.Exists(rFile)) Directory.Delete(rFile, recursive: true);
                else if (File.Exists(rFile)) File.Delete(rFile);
                File.Delete(iFile);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
