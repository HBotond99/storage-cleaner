using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using StorageCleaner.Core.Util;

namespace StorageCleaner.Core.Scanning;

public sealed class ScanOptions
{
    /// <summary>Number of worker threads. Defaults to the processor count (capped at 16).</summary>
    public int? MaxParallelism { get; init; }

    /// <summary>Count hard-linked files once (NTFS only). On by default.</summary>
    public bool DeduplicateHardLinks { get; init; } = true;

    /// <summary>Maximum number of individual errors kept in <see cref="ScanResult.Errors"/>.</summary>
    public int MaxRecordedErrors { get; init; } = 2000;
}

/// <summary>Live counters, written by scan workers and polled by the UI. Reads are lock-free.</summary>
public sealed class ScanProgress
{
    internal long files, folders, bytesOnDisk, errors;
    private volatile string? _currentPath;

    public long Files => Interlocked.Read(ref files);
    public long Folders => Interlocked.Read(ref folders);
    public long BytesOnDisk => Interlocked.Read(ref bytesOnDisk);
    public long Errors => Interlocked.Read(ref errors);
    public string? CurrentPath { get => _currentPath; internal set => _currentPath = value; }
}

/// <summary>Pauses scan workers between directories. Thread-safe.</summary>
public sealed class PauseGate
{
    private readonly ManualResetEventSlim _open = new(true);
    public bool IsPaused => !_open.IsSet;
    public void Pause() => _open.Reset();
    public void Resume() => _open.Set();
    internal void WaitWhilePaused(CancellationToken ct) => _open.Wait(ct);
}

public sealed record ScanError(string Path, int Win32Error, string Message);

public sealed class ScanResult
{
    public required FsNode Root { get; init; }
    public required string RootPath { get; init; }
    public required string FileSystem { get; init; }
    public required DateTime StartedUtc { get; init; }
    public required TimeSpan Duration { get; init; }
    /// <summary>False if the scan was cancelled. Unlisted folders carry <see cref="NodeFlags.Incomplete"/>.</summary>
    public required bool IsComplete { get; init; }
    public required bool HardLinksDeduplicated { get; init; }
    public required long ErrorCount { get; init; }
    public required long AccessDeniedCount { get; init; }
    public required IReadOnlyList<ScanError> Errors { get; init; }
}

/// <summary>
/// Parallel directory scanner. Safety properties:
/// <list type="bullet">
/// <item>Junctions, symbolic links and mount points (name-surrogate reparse points) are recorded but never entered,
/// so scans cannot loop or escape the chosen root.</item>
/// <item>Cloud placeholder files and not-yet-downloaded cloud folders are never opened.</item>
/// <item>Nothing is ever written or modified.</item>
/// </list>
/// </summary>
public static class Scanner
{
    public static Task<ScanResult> ScanAsync(string rootPath, ScanOptions? options = null, ScanProgress? progress = null,
        PauseGate? pause = null, CancellationToken cancellationToken = default)
        => Task.Run(() => Scan(rootPath, options, progress, pause, cancellationToken), CancellationToken.None);

    public static ScanResult Scan(string rootPath, ScanOptions? options = null, ScanProgress? progress = null,
        PauseGate? pause = null, CancellationToken cancellationToken = default)
    {
        options ??= new ScanOptions();
        progress ??= new ScanProgress();
        pause ??= new PauseGate();

        string root = PathUtil.Normalize(rootPath);
        var rootInfo = new DirectoryInfo(root);
        if (!rootInfo.Exists)
            throw new DirectoryNotFoundException($"Folder not found: {root}");

        string fileSystem = GetFileSystem(root);
        bool dedupe = options.DeduplicateHardLinks && fileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase);

        var rootNode = new FsNode(root, null, NodeFlags.Directory)
        {
            Attributes = rootInfo.Attributes,
            LastWriteFileTime = rootInfo.LastWriteTimeUtc.ToFileTimeUtc(),
        };

        var started = DateTime.UtcNow;
        var sw = Stopwatch.StartNew();
        int workers = Math.Clamp(options.MaxParallelism ?? Environment.ProcessorCount, 1, 16);
        var run = new ScanRun(rootNode, workers, dedupe, options.MaxRecordedErrors, progress, pause, cancellationToken);
        run.Execute();

        bool complete = !cancellationToken.IsCancellationRequested || run.Finished;
        if (!complete)
        {
            rootNode.Flags |= NodeFlags.Incomplete;
            foreach (var pending in run.Pending())
                pending.Node.Flags |= NodeFlags.Incomplete;
        }

        TreeAggregator.AggregateAll(rootNode);
        TreeAggregator.InternNames(rootNode);
        sw.Stop();

        return new ScanResult
        {
            Root = rootNode,
            RootPath = root,
            FileSystem = fileSystem,
            StartedUtc = started,
            Duration = sw.Elapsed,
            IsComplete = complete,
            HardLinksDeduplicated = dedupe,
            ErrorCount = progress.Errors,
            AccessDeniedCount = run.AccessDenied,
            Errors = run.RecordedErrors(),
        };
    }

    private static string GetFileSystem(string root)
    {
        try
        {
            var volume = Path.GetPathRoot(root);
            return volume is null ? "Unknown" : new DriveInfo(volume).DriveFormat;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "Unknown";
        }
    }

    internal static bool IsNameSurrogate(uint reparseTag) => (reparseTag & 0x20000000) != 0;

    internal const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
    internal const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
    internal const FileAttributes CloudMask = FileAttributes.Offline | RecallOnOpen | RecallOnDataAccess;

    private readonly record struct WorkItem(FsNode Node, string Path);

    private sealed unsafe class ScanRun
    {
        private readonly FsNode _root;
        private readonly int _workerCount;
        private readonly bool _dedupe;
        private readonly int _maxErrors;
        private readonly ScanProgress _progress;
        private readonly PauseGate _pause;
        private readonly CancellationToken _ct;

        private readonly ConcurrentStack<WorkItem> _stack = new();
        private readonly SemaphoreSlim _available = new(0);
        private long _outstanding;
        private volatile bool _finished;
        private long _accessDenied;

        private readonly ConcurrentQueue<ScanError> _errors = new();
        private int _errorSlots;

        // Hard-link detection: striped sets of file IDs, each guarded by its own lock.
        private const int Stripes = 64;
        private readonly HashSet<long>[] _ids;

        public ScanRun(FsNode root, int workers, bool dedupe, int maxErrors, ScanProgress progress, PauseGate pause, CancellationToken ct)
        {
            _root = root;
            _workerCount = workers;
            _dedupe = dedupe;
            _maxErrors = maxErrors;
            _progress = progress;
            _pause = pause;
            _ct = ct;
            _ids = dedupe ? Enumerable.Range(0, Stripes).Select(_ => new HashSet<long>()).ToArray() : [];
        }

        public bool Finished => _finished;
        public long AccessDenied => Interlocked.Read(ref _accessDenied);
        public IEnumerable<WorkItem> Pending() => _stack;
        public IReadOnlyList<ScanError> RecordedErrors() => _errors.ToArray();

        public void Execute()
        {
            _outstanding = 1;
            _stack.Push(new WorkItem(_root, _root.Name));
            _available.Release();

            var threads = new Thread[_workerCount];
            for (int i = 0; i < threads.Length; i++)
            {
                threads[i] = new Thread(WorkerLoop) { IsBackground = true, Name = $"Scan worker {i}" };
                threads[i].Start();
            }
            foreach (var t in threads) t.Join();
        }

        private void WorkerLoop()
        {
            byte* buffer = (byte*)NativeMemory.AlignedAlloc(NtDirectoryEnumerator.BufferSize, 8);
            var entries = new List<RawEntry>(512);
            try
            {
                while (true)
                {
                    try { _available.Wait(_ct); }
                    catch (OperationCanceledException) { return; }

                    if (_finished) return;
                    if (!_stack.TryPop(out var item)) continue;

                    try { _pause.WaitWhilePaused(_ct); }
                    catch (OperationCanceledException)
                    {
                        _stack.Push(item); // leave it for the "incomplete" marking
                        return;
                    }

                    ProcessDirectory(item, buffer, entries);

                    if (Interlocked.Decrement(ref _outstanding) == 0)
                    {
                        _finished = true;
                        _available.Release(_workerCount);
                    }
                }
            }
            finally
            {
                NativeMemory.AlignedFree(buffer);
            }
        }

        private void ProcessDirectory(WorkItem item, byte* buffer, List<RawEntry> entries)
        {
            _progress.CurrentPath = item.Path;
            entries.Clear();
            bool isRoot = ReferenceEquals(item.Node, _root);
            int error = NtDirectoryEnumerator.Enumerate(item.Path, buffer, NtDirectoryEnumerator.BufferSize, entries,
                openReparsePoint: !isRoot);
            if (error != 0)
            {
                RecordError(item, error);
                return;
            }

            var children = new FsNode[entries.Count];
            List<WorkItem>? subdirs = null;
            long files = 0, folders = 0, bytes = 0;

            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                bool isDir = (e.Attributes & FileAttributes.Directory) != 0;
                var flags = isDir ? NodeFlags.Directory : NodeFlags.None;
                if ((e.Attributes & CloudMask) != 0) flags |= NodeFlags.CloudPlaceholder;
                if (isDir && (e.Attributes & FileAttributes.ReparsePoint) != 0 && IsNameSurrogate(e.ReparseTag))
                    flags |= NodeFlags.LinkNotFollowed;

                var node = new FsNode(e.Name, item.Node, flags)
                {
                    Attributes = e.Attributes,
                    ReparseTag = e.ReparseTag,
                    LastWriteFileTime = e.LastWriteTime,
                    FileId = e.FileId,
                };
                children[i] = node;

                if (isDir)
                {
                    folders++;
                    // Do not enter links, and do not enter cloud folders that are not populated locally.
                    bool enter = (flags & NodeFlags.LinkNotFollowed) == 0
                                 && (e.Attributes & (FileAttributes.Offline | RecallOnOpen)) == 0;
                    if (enter)
                        (subdirs ??= []).Add(new WorkItem(node, System.IO.Path.Join(item.Path, e.Name)));
                }
                else
                {
                    files++;
                    node.Size = e.Size;
                    node.SizeOnDisk = e.AllocationSize;
                    if (_dedupe && e.FileId != 0 && !TryClaimFileId(e.FileId))
                        node.Flags |= NodeFlags.HardLinkDuplicate;
                    else
                        bytes += e.AllocationSize;
                }
            }

            item.Node.Children = children;
            Interlocked.Add(ref _progress.files, files);
            Interlocked.Add(ref _progress.folders, folders);
            Interlocked.Add(ref _progress.bytesOnDisk, bytes);

            if (subdirs is { Count: > 0 })
            {
                Interlocked.Add(ref _outstanding, subdirs.Count);
                _stack.PushRange(subdirs.ToArray());
                _available.Release(subdirs.Count);
            }
        }

        private bool TryClaimFileId(long id)
        {
            var set = _ids[(int)(((ulong)id * 0x9E3779B97F4A7C15UL) >> 58)];
            lock (set) return set.Add(id);
        }

        private void RecordError(WorkItem item, int win32Error)
        {
            const int ERROR_ACCESS_DENIED = 5;
            const int ERROR_FILE_NOT_FOUND = 2, ERROR_PATH_NOT_FOUND = 3;

            if (win32Error is ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND)
                return; // removed while we were scanning; nothing to report

            item.Node.Flags |= win32Error == ERROR_ACCESS_DENIED ? NodeFlags.AccessDenied : NodeFlags.Error;
            if (win32Error == ERROR_ACCESS_DENIED) Interlocked.Increment(ref _accessDenied);
            Interlocked.Increment(ref _progress.errors);
            if (Interlocked.Increment(ref _errorSlots) <= _maxErrors)
                _errors.Enqueue(new ScanError(item.Path, win32Error, new Win32Exception(win32Error).Message));
        }
    }
}
