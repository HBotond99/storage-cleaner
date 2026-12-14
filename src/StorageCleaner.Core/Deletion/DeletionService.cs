using StorageCleaner.Core.Safety;
using StorageCleaner.Core.Util;

namespace StorageCleaner.Core.Deletion;

public enum DeletionOutcome
{
    /// <summary>Permanently deleted and verified gone.</summary>
    Deleted,
    /// <summary>Moved to the Recycle Bin and verified gone from its location.</summary>
    Recycled,
    /// <summary>Some of the folder's contents were deleted; the rest failed (see failures).</summary>
    PartiallyDeleted,
    /// <summary>Scheduled for deletion at the next restart. No space has been freed yet.</summary>
    PendingReboot,
    /// <summary>Not attempted because something changed since it was confirmed.</summary>
    Skipped,
    /// <summary>The Recycle Bin could not take it; it was left untouched rather than deleted permanently.</summary>
    NotRecycled,
    /// <summary>Attempted, nothing was removed.</summary>
    Failed,
}

public sealed record ItemFailure(string Path, int Win32Error, string Message);

public sealed class DeletionItemResult
{
    public required PlannedItem Item { get; init; }
    public required DeletionOutcome Outcome { get; init; }
    public required string Message { get; init; }
    /// <summary>Space verified freed (items confirmed gone from disk, permanent mode only).</summary>
    public long BytesFreed { get; init; }
    /// <summary>Space now held in the Recycle Bin (freed only when the bin is emptied).</summary>
    public long BytesRecycled { get; init; }
    public IReadOnlyList<ItemFailure> Failures { get; init; } = [];
    public IReadOnlyList<string> LockingProcesses { get; init; } = [];
    /// <summary>True if the item no longer exists at its original path after the operation.</summary>
    public bool GoneFromDisk { get; init; }
    public bool NeedsAdministrator => Failures.Any(f => f.Win32Error == NativeFs.ERROR_ACCESS_DENIED);
    public bool IsLocked => Failures.Any(f => f.Win32Error is NativeFs.ERROR_SHARING_VIOLATION or NativeFs.ERROR_LOCK_VIOLATION);
}

public sealed record DriveSpaceChange(string Drive, long FreeBefore, long FreeAfter)
{
    public long Delta => FreeAfter - FreeBefore;
}

public sealed class DeletionReport
{
    public required DeletionMode Mode { get; init; }
    public required IReadOnlyList<DeletionItemResult> Results { get; init; }
    public required IReadOnlyList<DriveSpaceChange> DriveChanges { get; init; }
    public required bool Cancelled { get; init; }

    public long BytesFreed => Results.Sum(r => r.BytesFreed);
    public long BytesRecycled => Results.Sum(r => r.BytesRecycled);
    public int SucceededCount => Results.Count(r => r.Outcome is DeletionOutcome.Deleted or DeletionOutcome.Recycled);
    public IEnumerable<DeletionItemResult> Problems => Results.Where(r => r.Outcome is not (DeletionOutcome.Deleted or DeletionOutcome.Recycled));
}

public sealed record DeletionProgress(int Index, int Total, string CurrentPath);

/// <summary>
/// Executes a confirmed <see cref="DeletionPlan"/>. Every item is re-validated immediately before it is touched:
/// it must still exist, still pass the safety policy, (files) still have the size and timestamp the user saw, and its
/// parent folder must still resolve to the same real location (so a folder swapped for a link is never followed).
/// Space is only reported as freed when the item is verified gone.
/// </summary>
public sealed class DeletionService
{
    private readonly SafetyPolicy _policy;

    public DeletionService(SafetyPolicy policy) => _policy = policy;

    public Task<DeletionReport> ExecuteAsync(DeletionPlan plan, DeletionMode mode, bool cautionAcknowledged,
        IProgress<DeletionProgress>? progress = null, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<DeletionReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The shell's file operation engine is apartment-threaded: run everything on a dedicated STA thread.
        var thread = new Thread(() =>
        {
            try { tcs.SetResult(Execute(plan, mode, cautionAcknowledged, progress, ct)); }
            catch (Exception ex) { tcs.SetException(ex); }
        })
        { IsBackground = true, Name = "Deletion" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    /// <summary>Synchronous execution. For Recycle Bin mode this must run on an STA thread.</summary>
    public DeletionReport Execute(DeletionPlan plan, DeletionMode mode, bool cautionAcknowledged,
        IProgress<DeletionProgress>? progress = null, CancellationToken ct = default)
    {
        if (plan.RequiresAcknowledgement && !cautionAcknowledged)
            throw new InvalidOperationException("The plan contains items that need explicit acknowledgement before deletion.");

        var drives = plan.Items.Select(i => Path.GetPathRoot(i.Path)!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var freeBefore = drives.ToDictionary(d => d, FreeSpace, StringComparer.OrdinalIgnoreCase);

        var results = new List<DeletionItemResult>();
        bool cancelled = false;
        for (int i = 0; i < plan.Items.Count; i++)
        {
            if (ct.IsCancellationRequested)
            {
                cancelled = true;
                foreach (var rest in plan.Items.Skip(i))
                    results.Add(Result(rest, DeletionOutcome.Skipped, "Not attempted: the operation was cancelled."));
                break;
            }
            var item = plan.Items[i];
            progress?.Report(new DeletionProgress(i, plan.Items.Count, item.Path));
            results.Add(ExecuteOne(item, mode, ct));
        }

        return new DeletionReport
        {
            Mode = mode,
            Results = results,
            Cancelled = cancelled,
            DriveChanges = drives.Select(d => new DriveSpaceChange(d, freeBefore[d], FreeSpace(d))).ToList(),
        };
    }

    private DeletionItemResult ExecuteOne(PlannedItem item, DeletionMode mode, CancellationToken ct)
    {
        try
        {
            if (Revalidate(item, out long currentBytes) is { } problem)
                return Result(item, DeletionOutcome.Skipped, problem);

            return mode == DeletionMode.RecycleBin ? RecycleOne(item, currentBytes) : DeleteOne(item, currentBytes, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException
                                       or InvalidCastException or ArgumentException)
        {
            // Never let one item end the batch silently: report it, and whether it is still there.
            bool gone = !NativeFs.Exists(item.Path);
            return new DeletionItemResult
            {
                Item = item,
                Outcome = gone ? (mode == DeletionMode.RecycleBin ? DeletionOutcome.Recycled : DeletionOutcome.Deleted) : DeletionOutcome.Failed,
                Message = gone ? $"It is gone, but Windows reported an error: {ex.Message}" : $"Not deleted: {ex.Message}",
                GoneFromDisk = gone,
                Failures = gone ? [] : [new ItemFailure(item.Path, ex.HResult & 0xFFFF, ex.Message)],
            };
        }
    }

    /// <summary>Returns a reason to skip, or null if the item may be deleted now.</summary>
    private string? Revalidate(PlannedItem item, out long currentBytes)
    {
        currentBytes = item.ExpectedBytes;
        var c = item.Candidate;
        string ext = PathUtil.ToExtended(item.Path);

        var attrs = NativeFs.TryGetAttributes(ext);
        if (attrs is null) return "It no longer exists (already removed?).";
        bool isDir = (attrs.Value & FileAttributes.Directory) != 0;
        if (isDir != c.IsDirectory) return "It changed from a file to a folder (or vice versa) since the scan. Refresh and try again.";
        bool isLinkNow = (attrs.Value & FileAttributes.ReparsePoint) != 0 && isDir;
        if (isDir && isLinkNow != c.IsLink)
            return isLinkNow
                ? "This folder has been replaced by a link since the scan. Not deleted, for safety. Refresh and try again."
                : "This link has been replaced by a real folder since the scan. Refresh and try again.";

        var verdict = _policy.Evaluate(item.Path, c.IsDirectory);
        if (verdict.Level == SafetyLevel.Blocked) return $"Protected location: {verdict.Reason}";

        if (item.ParentFinalPathAtPlan is { } expectedParent && Path.GetDirectoryName(item.Path) is { } parent)
        {
            var nowParent = NativeFs.FinalPath(parent);
            if (nowParent is not null && !string.Equals(nowParent, expectedParent, StringComparison.OrdinalIgnoreCase))
                return $"Its folder now resolves to a different location ({nowParent}). Not deleted, for safety.";
        }

        if (c.KeptCopies is { } kept && !kept.Any(k => KeptCopyIntact(k, item.Path)))
            return "None of the copies you chose to keep is still there unchanged, so this copy was not deleted (at least one copy is always kept).";

        if (!c.IsDirectory)
        {
            var fi = new FileInfo(ext);
            if (c.LastWriteFileTime != 0 && (fi.Length != c.Size || fi.LastWriteTimeUtc.ToFileTimeUtc() != c.LastWriteFileTime))
                return "The file changed since the scan (different size or date). Refresh and review it again.";
            if (!c.IsLink && NativeFs.LinkCount(item.Path) > 1)
                currentBytes = 0; // other hard links keep the data alive
        }
        return null;
    }

    /// <summary>The kept copy still exists as an ordinary file (not a link) with the size and date seen when the duplicates were found.</summary>
    private static bool KeptCopyIntact(KeptCopy k, string deleting)
    {
        string p;
        try { p = PathUtil.Normalize(k.Path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        if (string.Equals(p, deleting, StringComparison.OrdinalIgnoreCase)) return false;
        if (NativeFs.OpenForRead(p, out var h, out var id) != 0) return false;
        h.Dispose();
        return (id.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0
            && id.Size == k.Size && id.LastWriteFileTime == k.LastWriteFileTime;
    }

    private DeletionItemResult RecycleOne(PlannedItem item, long bytes)
    {
        var r = ShellRecycler.Recycle(item.Path);
        bool gone = !NativeFs.Exists(item.Path);
        if (r.RefusedPermanentDelete)
            return Result(item, DeletionOutcome.NotRecycled,
                "Windows can't put this in the Recycle Bin (too large for the bin, or the drive has no Recycle Bin). " +
                "It was left untouched. Use permanent deletion if you want to remove it.", gone: gone);
        if (gone && r.Recycled)
            return Result(item, DeletionOutcome.Recycled, "Moved to the Recycle Bin.", recycled: bytes, gone: true);

        int win32 = Win32FromHResult(r.HResult);
        var failure = new ItemFailure(item.Path, win32, Describe(r.HResult, win32));
        // The shell reports locks with various codes; ask the Restart Manager whenever the item is still there.
        var locks = gone ? [] : LockInspector.FindLockingProcesses(FilesToInspect(item));
        string message = gone
            ? "It is gone from its location, but Windows did not confirm it reached the Recycle Bin."
            : (locks.Count > 0 ? "The file is in use by another program." : failure.Message) + LockSuffix(locks);
        return new DeletionItemResult
        {
            Item = item,
            Outcome = gone ? DeletionOutcome.Recycled : DeletionOutcome.Failed,
            Message = message,
            BytesRecycled = gone ? bytes : 0,
            GoneFromDisk = gone,
            Failures = gone ? [] : [failure],
            LockingProcesses = locks,
        };
    }

    private DeletionItemResult DeleteOne(PlannedItem item, long bytes, CancellationToken ct)
    {
        var r = SafeTreeDeleter.Delete(item.Path, item.Candidate.IsDirectory, ct);
        bool gone = !NativeFs.Exists(item.Path);
        long freed = item.Candidate.IsDirectory ? (item.Candidate.IsLink ? 0 : r.BytesFreed) : (gone ? bytes : 0);

        var failures = r.Failures.Select(f => new ItemFailure(f.Path, f.Error, NativeFs.Message(f.Error))).ToList();
        var lockedFiles = failures.Where(f => IsLockError(f.Win32Error)).Select(f => f.Path).ToList();
        var locks = lockedFiles.Count > 0 ? LockInspector.FindLockingProcesses(lockedFiles) : [];

        if (gone && failures.Count == 0)
            return new DeletionItemResult
            {
                Item = item, Outcome = DeletionOutcome.Deleted, BytesFreed = freed, GoneFromDisk = true,
                Message = item.Candidate.IsLink ? "Link removed (its target was not touched)." : "Deleted permanently.",
            };

        bool partial = r.FilesDeleted > 0 || r.FoldersDeleted > 0;
        string summary = r.Cancelled ? "Cancelled part-way. " : "";
        summary += partial
            ? $"Partly deleted: {r.FilesDeleted:N0} files removed ({ByteSize.Format(freed)}), {failures.Count:N0} items could not be removed."
            : failures.FirstOrDefault()?.Message ?? "Nothing was removed.";
        return new DeletionItemResult
        {
            Item = item,
            Outcome = partial ? DeletionOutcome.PartiallyDeleted : DeletionOutcome.Failed,
            Message = summary + LockSuffix(locks),
            BytesFreed = freed,
            GoneFromDisk = gone,
            Failures = failures,
            LockingProcesses = locks,
        };
    }

    /// <summary>
    /// Schedules what is left of failed items for deletion at the next restart. Requires administrator rights.
    /// Space is not freed until Windows restarts.
    /// </summary>
    public IReadOnlyList<DeletionItemResult> ScheduleForReboot(IEnumerable<DeletionItemResult> failed)
    {
        var output = new List<DeletionItemResult>();
        foreach (var r in failed)
        {
            var paths = new List<string>();
            if (r.Item.Candidate.IsDirectory)
            {
                // Remaining files first, then remaining folders deepest-first (a folder can only go once it is empty).
                var dir = new DirectoryInfo(PathUtil.ToExtended(r.Item.Path));
                if (dir.Exists)
                {
                    var opts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true };
                    paths.AddRange(dir.EnumerateFiles("*", opts).Select(f => f.FullName));
                    paths.AddRange(dir.EnumerateDirectories("*", opts).Select(d => d.FullName).OrderByDescending(p => p.Length));
                    paths.Add(dir.FullName);
                }
            }
            else paths.Add(PathUtil.ToExtended(r.Item.Path));

            int firstError = 0;
            foreach (var p in paths)
            {
                int err = NativeFs.DeleteOnReboot(p.StartsWith(@"\\?\", StringComparison.Ordinal) ? p : PathUtil.ToExtended(p));
                if (err != 0 && firstError == 0) firstError = err;
            }
            output.Add(firstError == 0
                ? new DeletionItemResult
                {
                    Item = r.Item, Outcome = DeletionOutcome.PendingReboot, BytesFreed = r.BytesFreed,
                    Message = "Will be deleted when Windows restarts. The space is not freed until then.",
                }
                : new DeletionItemResult
                {
                    Item = r.Item, Outcome = r.Outcome, BytesFreed = r.BytesFreed, Failures = r.Failures,
                    Message = $"Could not schedule deletion at restart: {NativeFs.Message(firstError)}",
                });
        }
        return output;
    }

    private static IEnumerable<string> FilesToInspect(PlannedItem item)
    {
        if (!item.Candidate.IsDirectory) return [item.Path];
        try
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            return Directory.EnumerateFiles(PathUtil.ToExtended(item.Path), "*", opts).Take(1000).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static DeletionItemResult Result(PlannedItem item, DeletionOutcome outcome, string message, long recycled = 0, bool gone = false)
        => new() { Item = item, Outcome = outcome, Message = message, BytesRecycled = recycled, GoneFromDisk = gone };

    private static bool IsLockError(int e) => e is NativeFs.ERROR_SHARING_VIOLATION or NativeFs.ERROR_LOCK_VIOLATION;
    private static string LockSuffix(IReadOnlyList<string> locks) => locks.Count == 0 ? "" : $" In use by: {string.Join(", ", locks)}.";

    private static int Win32FromHResult(int hr) => (hr & 0xFFFF0000) == 0x80070000 ? hr & 0xFFFF : hr;

    private static string Describe(int hr, int win32) => hr switch
    {
        ShellRecycler.COPYENGINE_E_RECYCLE_BIN_NOT_FOUND => "This drive has no Recycle Bin.",
        _ when win32 != hr => NativeFs.Message(win32),
        _ => $"Windows reported error 0x{hr:X8}.",
    };

    private static long FreeSpace(string root)
    {
        try { return new DriveInfo(root).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return -1; }
    }
}
