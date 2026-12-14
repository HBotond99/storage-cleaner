using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace StorageCleaner.Core.Scanning;

/// <summary>
/// Saves scan trees to compact compressed files so a scan survives restarts.
/// One file per scanned root, in <c>%LOCALAPPDATA%\StorageCleaner\Cache</c>.
/// Writes go to a temporary file that is then renamed, so a crash never leaves a half-written cache.
/// </summary>
public static class ScanCache
{
    private const uint Magic = 0x31434353; // "SCC1"
    private const int Version = 2;

    public static string DefaultDirectory { get; } = Path.Join(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StorageCleaner", "Cache");

    public static string FileFor(string rootPath, string? directory = null)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(rootPath.ToUpperInvariant()));
        return Path.Join(directory ?? DefaultDirectory, Convert.ToHexString(hash, 0, 8) + ".scan");
    }

    public static string Save(ScanResult result, string? directory = null)
    {
        string file = FileFor(result.RootPath, directory);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temp = file + ".tmp";

        using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        using (var z = new ZLibStream(fs, CompressionLevel.Fastest))
        using (var w = new BinaryWriter(z, Encoding.UTF8))
        {
            w.Write(Magic);
            w.Write(Version);
            w.Write(result.RootPath);
            w.Write(result.FileSystem);
            w.Write(result.StartedUtc.Ticks);
            w.Write(result.Duration.Ticks);
            w.Write(result.IsComplete);
            w.Write(result.HardLinksDeduplicated);
            w.Write(result.ErrorCount);
            w.Write(result.AccessDeniedCount);
            w.Write(result.Errors.Count);
            foreach (var e in result.Errors)
            {
                w.Write(e.Path);
                w.Write(e.Win32Error);
                w.Write(e.Message);
            }

            // Nodes in pre-order: each node followed by its children. Compact encoding:
            //  - names go through a table: an index, followed by the string only the first time it appears;
            //  - numbers are 7-bit varints; directory totals are not stored (recomputed on load).
            var names = new Dictionary<string, int>(StringComparer.Ordinal);
            var stack = new Stack<FsNode>();
            stack.Push(result.Root);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                if (names.TryGetValue(n.Name, out int idx))
                {
                    w.Write7BitEncodedInt(idx);
                }
                else
                {
                    w.Write7BitEncodedInt(names.Count);
                    names.Add(n.Name, names.Count);
                    w.Write(n.Name);
                }
                w.Write7BitEncodedInt((int)n.Flags);
                w.Write7BitEncodedInt((int)n.Attributes);
                if ((n.Attributes & FileAttributes.ReparsePoint) != 0) w.Write(n.ReparseTag);
                w.Write7BitEncodedInt64(n.LastWriteFileTime);
                if (n.IsDirectory)
                {
                    w.Write7BitEncodedInt(n.Children.Length);
                    for (int i = n.Children.Length - 1; i >= 0; i--) stack.Push(n.Children[i]);
                }
                else
                {
                    w.Write7BitEncodedInt64(n.Size);
                    w.Write7BitEncodedInt64(n.SizeOnDisk);
                    w.Write7BitEncodedInt64(n.FileId);
                }
            }
        }

        File.Move(temp, file, overwrite: true);
        return file;
    }

    public static ScanResult Load(string file)
    {
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        using var z = new ZLibStream(fs, CompressionMode.Decompress);
        using var r = new BinaryReader(z, Encoding.UTF8);

        if (r.ReadUInt32() != Magic || r.ReadInt32() != Version)
            throw new InvalidDataException("Not a Storage Cleaner scan cache, or an incompatible version.");

        string rootPath = r.ReadString();
        string fileSystem = r.ReadString();
        var started = new DateTime(r.ReadInt64(), DateTimeKind.Utc);
        var duration = new TimeSpan(r.ReadInt64());
        bool complete = r.ReadBoolean();
        bool dedupe = r.ReadBoolean();
        long errorCount = r.ReadInt64();
        long denied = r.ReadInt64();
        int recorded = r.ReadInt32();
        var errors = new List<ScanError>(recorded);
        for (int i = 0; i < recorded; i++)
            errors.Add(new ScanError(r.ReadString(), r.ReadInt32(), r.ReadString()));

        var nameTable = new List<string>();
        FsNode ReadNode(FsNode? parent, out int childCount)
        {
            int idx = r.Read7BitEncodedInt();
            string name;
            if (idx == nameTable.Count) { name = r.ReadString(); nameTable.Add(name); }
            else if ((uint)idx < (uint)nameTable.Count) name = nameTable[idx];
            else throw new InvalidDataException("Corrupt name table.");

            var flags = (NodeFlags)r.Read7BitEncodedInt();
            var attrs = (FileAttributes)r.Read7BitEncodedInt();
            var n = new FsNode(name, parent, flags)
            {
                Attributes = attrs,
                ReparseTag = (attrs & FileAttributes.ReparsePoint) != 0 ? r.ReadUInt32() : 0,
                LastWriteFileTime = r.Read7BitEncodedInt64(),
            };
            childCount = 0;
            if (n.IsDirectory)
            {
                childCount = r.Read7BitEncodedInt();
                if (childCount > 0) n.Children = new FsNode[childCount];
            }
            else
            {
                n.Size = r.Read7BitEncodedInt64();
                n.SizeOnDisk = r.Read7BitEncodedInt64();
                n.FileId = r.Read7BitEncodedInt64();
            }
            return n;
        }

        var root = ReadNode(null, out int rootChildren);
        var pending = new Stack<(FsNode Node, int Next)>();
        if (rootChildren > 0) pending.Push((root, 0));
        while (pending.Count > 0)
        {
            var (parent, next) = pending.Pop();
            var child = ReadNode(parent, out int cc);
            parent.Children[next] = child;
            if (next + 1 < parent.Children.Length) pending.Push((parent, next + 1));
            if (cc > 0) pending.Push((child, 0));
        }

        TreeAggregator.AggregateAll(root);
        return new ScanResult
        {
            Root = root,
            RootPath = rootPath,
            FileSystem = fileSystem,
            StartedUtc = started,
            Duration = duration,
            IsComplete = complete,
            HardLinksDeduplicated = dedupe,
            ErrorCount = errorCount,
            AccessDeniedCount = denied,
            Errors = errors,
        };
    }

    /// <summary>The most recently written cache in <paramref name="directory"/>, or null if none can be read.</summary>
    public static ScanResult? TryLoadLatest(string? directory = null)
    {
        var dir = new DirectoryInfo(directory ?? DefaultDirectory);
        if (!dir.Exists) return null;
        foreach (var f in dir.EnumerateFiles("*.scan").OrderByDescending(f => f.LastWriteTimeUtc))
        {
            try { return Load(f.FullName); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException or UnauthorizedAccessException)
            {
                // Corrupt or unreadable cache: try the next one.
            }
        }
        return null;
    }
}
