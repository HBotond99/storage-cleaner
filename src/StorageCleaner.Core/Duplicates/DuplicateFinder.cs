using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using StorageCleaner.Core.Deletion;
using StorageCleaner.Core.Safety;
using StorageCleaner.Core.Scanning;

namespace StorageCleaner.Core.Duplicates;

public sealed record DuplicateOptions
{
    /// <summary>Files smaller than this are ignored.</summary>
    public long MinSize { get; init; } = 1 << 20;
    /// <summary>Only files of this category, or all when null.</summary>
    public FileCategory? Category { get; init; }
    /// <summary>
    /// How many files are read at once (all candidates are on one volume). Null: automatic, from the disk type
    /// (one at a time on a hard disk, where parallel reads only add seeking; several on an SSD).
    /// </summary>
    public int? MaxParallelReads { get; init; }
}

public enum DuplicateStage
{
    /// <summary>Picking candidate files from the scan and grouping them by size.</summary>
    Collecting,
    /// <summary>Hashing the start and end of each same-size file.</summary>
    Comparing,
    /// <summary>Hashing whole files that still look identical.</summary>
    Verifying,
}

public sealed record DuplicateProgress(DuplicateStage Stage, int FilesDone, int FilesTotal, long BytesDone, long BytesTotal, string? CurrentPath);

public sealed class DuplicateCopy
{
    internal DuplicateCopy(FsNode node, string path)
    {
        Node = node;
        Path = path;
    }

    public FsNode Node { get; }
    public string Path { get; }
    public string Name => Node.Name;
    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? Path;
    public long SizeOnDisk => Node.SizeOnDisk;
    public long LastWriteFileTime => Node.LastWriteFileTime;
    public long CreationFileTime { get; internal set; }
    /// <summary>The file has other names (hard links), so deleting this name frees no space.</summary>
    public bool HasOtherHardLinks { get; internal set; }
    /// <summary>In Program Files, AppData, Windows, an app's folder or similar: programs expect it to stay.</summary>
    public bool InAppOrSystemArea { get; internal set; }
}

/// <summary>Files with identical content (same size and SHA-256), each a separate physical file.</summary>
public sealed class DuplicateGroup
{
    internal DuplicateGroup(long size, string hash, List<DuplicateCopy> copies)
    {
        Size = size;
        Hash = hash;
        CopiesList = copies;
    }

    internal List<DuplicateCopy> CopiesList { get; }
    public IReadOnlyList<DuplicateCopy> Copies => CopiesList;
    public long Size { get; }
    /// <summary>SHA-256 of the content, hex.</summary>
    public string Hash { get; }

    /// <summary>The copy suggested to keep, or null when keeping all copies is suggested.</summary>
    public DuplicateCopy? Suggested { get; internal set; }
    public string? SuggestionReason { get; internal set; }
    /// <summary>Set when every copy should be kept (a copy is in a program or system folder).</summary>
    public string? Warning { get; internal set; }
    public bool KeepAllSuggested => Suggested is null;

    /// <summary>
    /// Most space that keeping one copy and deleting the rest can free. Deleting a copy that has other hard links
    /// frees nothing, so the best copy to keep is one of those if any; otherwise the largest on disk.
    /// </summary>
    public long RecoverableBytes
    {
        get
        {
            if (CopiesList.Count < 2) return 0;
            var freeing = CopiesList.Where(c => !c.HasOtherHardLinks).Select(c => c.SizeOnDisk).ToList();
            if (freeing.Count == 0) return 0;
            return freeing.Count == CopiesList.Count ? freeing.Sum() - freeing.Max() : freeing.Sum();
        }
    }

    /// <summary>Forgets copies that no longer exist (e.g. after they were deleted).</summary>
    public void RemoveCopies(Func<DuplicateCopy, bool> predicate)
    {
        CopiesList.RemoveAll(c => predicate(c));
        if (Suggested is not null && !CopiesList.Contains(Suggested)) { Suggested = null; SuggestionReason = null; }
    }
}

public sealed record UnreadableFile(string Path, string Message);

public sealed class DuplicateScanResult
{
    public required FsNode Scope { get; init; }
    public required DuplicateOptions Options { get; init; }
    public required IReadOnlyList<DuplicateGroup> Groups { get; init; }
    /// <summary>Files that met the filters.</summary>
    public int CandidateFiles { get; init; }
    /// <summary>Files that had at least one other file of exactly the same size.</summary>
    public int SameSizeFiles { get; init; }
    public long BytesRead { get; init; }
    public int CacheHits { get; init; }
    /// <summary>Files that could not be read; they are not in any group.</summary>
    public required IReadOnlyList<UnreadableFile> Unreadable { get; init; }
    /// <summary>Files that changed or disappeared since the scan; they are not in any group.</summary>
    public required IReadOnlyList<string> ChangedSinceScan { get; init; }
    /// <summary>The search was cancelled. Groups found so far are complete and correct, but more may exist.</summary>
    public bool Cancelled { get; init; }
    public TimeSpan Elapsed { get; init; }
    /// <summary>True: hard disk; false: SSD; null: unknown.</summary>
    public bool? SeekPenalty { get; init; }
    public DateTime FinishedUtc { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// Finds files with identical content in a scan tree, reading as little as possible: candidates come from the scan
/// (no second walk), are grouped by exact size, hard links are collapsed (they are one file), then the first and last
/// 64 KB are hashed, and only files that still match are hashed in full (SHA-256). Hashes are cached by file identity.
/// Nothing here deletes anything.
/// </summary>
public sealed class DuplicateFinder
{
    public const int PartialChunk = 64 * 1024;
    private const int FullBuffer = 1 << 20;
    private const FileAttributes Skip = FileAttributes.ReparsePoint | FileAttributes.Offline
        | (FileAttributes)0x40000 /* RECALL_ON_OPEN */ | (FileAttributes)0x400000 /* RECALL_ON_DATA_ACCESS */;

    private readonly SafetyPolicy _policy;
    private readonly HashCache _cache;
    private readonly KeepAdvisor _advisor;

    public DuplicateFinder(SafetyPolicy policy, HashCache cache, KeepAdvisor advisor)
    {
        _policy = policy;
        _cache = cache;
        _advisor = advisor;
    }

    private sealed class Candidate(FsNode node, string path)
    {
        public readonly FsNode Node = node;
        public readonly string Path = path;
        public byte[]? Partial;
        public byte[]? Full;
        public long CreationFileTime;
        public int Links;
        public bool Failed;
    }

    public Task<DuplicateScanResult> FindAsync(FsNode scope, DuplicateOptions? options = null,
        IProgress<DuplicateProgress>? progress = null, CancellationToken ct = default)
        => Task.Run(() => Find(scope, options ?? new DuplicateOptions(), progress, ct), CancellationToken.None);

    public DuplicateScanResult Find(FsNode scope, DuplicateOptions options, IProgress<DuplicateProgress>? progress, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var unreadable = new ConcurrentBag<UnreadableFile>();
        var changed = new ConcurrentBag<string>();
        long bytesRead = 0;
        int cacheHits = 0;
        bool cancelled = false;
        var reporter = new Reporter(progress);

        // 1. Candidates by exact size; singletons dropped; hard links collapsed (same file ID = same file).
        reporter.Report(new DuplicateProgress(DuplicateStage.Collecting, 0, 0, 0, 0, null), force: true);
        int candidateCount = 0;
        var bySize = new Dictionary<long, List<FsNode>>();
        foreach (var n in TreeQueries.EnumerateAll(scope))
        {
            if (n.IsDirectory || n.Size < Math.Max(1, options.MinSize)) continue;
            if (n.Has(NodeFlags.HardLinkDuplicate) || n.Has(NodeFlags.CloudPlaceholder) || (n.Attributes & Skip) != 0) continue;
            if (options.Category is { } cat && FileCategories.Of(n) != cat) continue;
            candidateCount++;
            if (!bySize.TryGetValue(n.Size, out var list)) bySize[n.Size] = list = [];
            list.Add(n);
        }
        var sameSize = new List<List<Candidate>>();
        foreach (var list in bySize.Values)
        {
            if (list.Count < 2) continue;
            var distinct = list.Where(n => n.FileId == 0).Concat(list.Where(n => n.FileId != 0).DistinctBy(n => n.FileId)).ToList();
            if (distinct.Count >= 2) sameSize.Add(distinct.Select(n => new Candidate(n, n.FullPath)).ToList());
        }
        int sameSizeCount = sameSize.Sum(g => g.Count);

        uint volume = NativeFs.VolumeSerial(scope.FullPath) ?? 0;
        HashCache.Key KeyOf(Candidate c) => new(volume, c.Node.FileId, c.Node.Size, c.Node.LastWriteFileTime);

        bool? seekPenalty = NativeFs.HasSeekPenalty(scope.FullPath);
        int Parallelism(int ssd) => Math.Max(1, options.MaxParallelReads ?? (seekPenalty switch { true => 1, false => ssd, null => 2 }));
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Parallelism(8), CancellationToken = ct };
        var parallelFull = new ParallelOptions { MaxDegreeOfParallelism = Parallelism(4), CancellationToken = ct };
        List<List<Candidate>> survivors = [];
        try
        {
            // 2. Partial hash (start + end). Small files are read whole here, which is also their full hash.
            var all = sameSize.SelectMany(g => g).ToList();
            int done = 0;
            Parallel.ForEach(all, parallel, c =>
            {
                var key = KeyOf(c);
                bool small = c.Node.Size <= 2 * PartialChunk;
                // A cached hash describes the file as the scan saw it: use it only if the file on disk is still that file.
                var cached = small ? _cache.GetFull(key) : _cache.GetPartial(key);
                if (cached is not null)
                {
                    if (StillAsScanned(c, volume, unreadable, changed))
                    {
                        if (small) c.Full = cached;
                        c.Partial = cached;
                        Interlocked.Increment(ref cacheHits);
                    }
                }
                else
                {
                    var h = Read(c, volume, full: small, null, ct, unreadable, changed, ref bytesRead);
                    if (h is not null)
                    {
                        c.Partial = h;
                        if (small) { c.Full = h; _cache.SetFull(key, h); }
                        else _cache.SetPartial(key, h);
                    }
                }
                int d = Interlocked.Increment(ref done);
                reporter.Report(new DuplicateProgress(DuplicateStage.Comparing, d, all.Count, 0, 0, c.Path));
            });

            survivors = sameSize
                .SelectMany(g => g.Where(c => c.Partial is not null).GroupBy(c => Convert.ToHexString(c.Partial!)))
                .Where(g => g.Count() >= 2)
                .Select(g => g.ToList())
                .ToList();

            // 3. Full hash of what still matches.
            var toHash = survivors.SelectMany(g => g).Where(c => c.Full is null).ToList();
            long totalBytes = toHash.Sum(c => c.Node.Size);
            long hashedBytes = 0;
            int fullDone = 0;
            var progressBytes = new Action<long>(b =>
            {
                long now = Interlocked.Add(ref hashedBytes, b);
                reporter.Report(new DuplicateProgress(DuplicateStage.Verifying, Volatile.Read(ref fullDone), toHash.Count, now, totalBytes, null));
            });
            reporter.Report(new DuplicateProgress(DuplicateStage.Verifying, 0, toHash.Count, 0, totalBytes, null), force: true);
            Parallel.ForEach(toHash, parallelFull, c =>
            {
                var key = KeyOf(c);
                if (_cache.GetFull(key) is { } cached)
                {
                    if (StillAsScanned(c, volume, unreadable, changed))
                    {
                        c.Full = cached;
                        Interlocked.Increment(ref cacheHits);
                    }
                    Interlocked.Add(ref hashedBytes, c.Node.Size);
                }
                else
                {
                    var h = Read(c, volume, full: true, progressBytes, ct, unreadable, changed, ref bytesRead);
                    if (h is not null) { c.Full = h; _cache.SetFull(key, h); }
                }
                int d = Interlocked.Increment(ref fullDone);
                reporter.Report(new DuplicateProgress(DuplicateStage.Verifying, d, toHash.Count, Volatile.Read(ref hashedBytes), totalBytes, c.Path));
            });
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        // 4. Groups of identical full hashes. After a cancel, only fully verified files are grouped, so every group is real.
        var groups = new List<DuplicateGroup>();
        foreach (var g in survivors.SelectMany(s => s.Where(c => c.Full is not null && !c.Failed).GroupBy(c => Convert.ToHexString(c.Full!))))
        {
            var members = g.ToList();
            if (members.Count < 2) continue;
            var copies = new List<DuplicateCopy>();
            foreach (var c in members)
            {
                var copy = new DuplicateCopy(c.Node, c.Path)
                {
                    CreationFileTime = c.CreationFileTime != 0 ? c.CreationFileTime : CreationTime(c.Path),
                    HasOtherHardLinks = (c.Links != 0 ? c.Links : NativeFs.LinkCount(c.Path)) > 1,
                    InAppOrSystemArea = _policy.IsApplicationOrSystemArea(c.Path),
                };
                copies.Add(copy);
            }
            var group = new DuplicateGroup(members[0].Node.Size, g.Key, copies);
            _advisor.Advise(group);
            groups.Add(group);
        }
        groups.Sort((a, b) => b.RecoverableBytes.CompareTo(a.RecoverableBytes));

        try { _cache.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Debug.WriteLine($"Hash cache not saved: {ex.Message}"); }

        return new DuplicateScanResult
        {
            Scope = scope,
            Options = options,
            Groups = groups,
            CandidateFiles = candidateCount,
            SameSizeFiles = sameSizeCount,
            BytesRead = bytesRead,
            CacheHits = cacheHits,
            Unreadable = [.. unreadable.OrderBy(u => u.Path, StringComparer.OrdinalIgnoreCase)],
            ChangedSinceScan = [.. changed.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)],
            Cancelled = cancelled,
            Elapsed = sw.Elapsed,
            SeekPenalty = seekPenalty,
        };
    }

    /// <summary>
    /// Opens the file (never through a link), checks it is still the file the scan saw, and hashes either the whole
    /// content or its size + first and last 64 KB. Returns null (and records why) if it can't be read or has changed.
    /// </summary>
    private static byte[]? Read(Candidate c, uint volume, bool full, Action<long>? onBytes, CancellationToken ct,
        ConcurrentBag<UnreadableFile> unreadable, ConcurrentBag<string> changed, ref long bytesRead)
    {
        int err = NativeFs.OpenForRead(c.Path, out var handle, out var id);
        if (err != 0)
        {
            c.Failed = true;
            if (err is NativeFs.ERROR_FILE_NOT_FOUND or NativeFs.ERROR_PATH_NOT_FOUND) changed.Add(c.Path);
            else unreadable.Add(new UnreadableFile(c.Path, NativeFs.Message(err)));
            return null;
        }
        using (handle)
        {
            if (!Matches(c, id, volume))
            {
                c.Failed = true;
                changed.Add(c.Path);
                return null;
            }
            c.CreationFileTime = id.CreationFileTime;
            c.Links = id.Links;
            try
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long size = id.Size;
                if (!full)
                {
                    // Only called for files larger than two chunks, so head and tail don't overlap.
                    var head = new byte[PartialChunk];
                    var tail = new byte[PartialChunk];
                    if (!ReadExactly(handle, head, 0) || !ReadExactly(handle, tail, size - PartialChunk)) return Changed();
                    Interlocked.Add(ref bytesRead, 2 * PartialChunk);
                    hash.AppendData(BitConverter.GetBytes(size));
                    hash.AppendData(head);
                    hash.AppendData(tail);
                    return hash.GetHashAndReset();
                }

                var rented = ArrayPool<byte>.Shared.Rent(FullBuffer);
                try
                {
                    long offset = 0;
                    while (offset < size)
                    {
                        ct.ThrowIfCancellationRequested();
                        int n = RandomAccess.Read(handle, rented.AsSpan(0, (int)Math.Min(FullBuffer, size - offset)), offset);
                        if (n <= 0) return Changed(); // shrank while reading
                        hash.AppendData(rented, 0, n);
                        offset += n;
                        Interlocked.Add(ref bytesRead, n);
                        onBytes?.Invoke(n);
                    }
                    if (RandomAccess.GetLength(handle) != size) return Changed();
                }
                finally { ArrayPool<byte>.Shared.Return(rented); }
                return hash.GetHashAndReset();
            }
            catch (IOException ex)
            {
                c.Failed = true;
                unreadable.Add(new UnreadableFile(c.Path, ex.Message));
                return null;
            }
        }

        byte[]? Changed()
        {
            c.Failed = true;
            changed.Add(c.Path);
            return null;
        }
    }

    /// <summary>Checks, without reading content, that the file is still exactly what the scan recorded.</summary>
    private static bool StillAsScanned(Candidate c, uint volume, ConcurrentBag<UnreadableFile> unreadable, ConcurrentBag<string> changed)
    {
        int err = NativeFs.GetIdentity(c.Path, out var id);
        if (err == 0 && Matches(c, id, volume))
        {
            c.CreationFileTime = id.CreationFileTime;
            c.Links = id.Links;
            return true;
        }
        c.Failed = true;
        if (err is 0 or NativeFs.ERROR_FILE_NOT_FOUND or NativeFs.ERROR_PATH_NOT_FOUND) changed.Add(c.Path);
        else unreadable.Add(new UnreadableFile(c.Path, NativeFs.Message(err)));
        return false;
    }

    private static bool Matches(Candidate c, FileIdentity id, uint volume) =>
        (id.Attributes & (Skip | FileAttributes.Directory)) == 0 && id.Size == c.Node.Size
        && id.LastWriteFileTime == c.Node.LastWriteFileTime
        && (c.Node.FileId == 0 || id.FileId == c.Node.FileId) && (volume == 0 || id.VolumeSerial == volume);

    private static bool ReadExactly(SafeFileHandle h, Span<byte> buffer, long offset)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = RandomAccess.Read(h, buffer[total..], offset + total);
            if (n <= 0) return false;
            total += n;
        }
        return true;
    }

    private static long CreationTime(string path)
    {
        try { return File.GetCreationTimeUtc(Util.PathUtil.ToExtended(path)).ToFileTimeUtc(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return 0; }
    }

    /// <summary>Rate-limits progress reports (they marshal to the UI thread).</summary>
    private sealed class Reporter(IProgress<DuplicateProgress>? target)
    {
        private long _last;
        public void Report(DuplicateProgress p, bool force = false)
        {
            if (target is null) return;
            long now = Environment.TickCount64;
            long last = Interlocked.Read(ref _last);
            if (!force && now - last < 100) return;
            if (!force && Interlocked.CompareExchange(ref _last, now, last) != last) return;
            if (force) Interlocked.Exchange(ref _last, now);
            target.Report(p);
        }
    }
}
