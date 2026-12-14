using System.Text;

namespace StorageCleaner.Core.Scanning;

[Flags]
public enum NodeFlags
{
    None = 0,
    Directory = 1 << 0,
    /// <summary>The directory could not be opened or listed (access denied).</summary>
    AccessDenied = 1 << 1,
    /// <summary>A junction, symbolic link or mount point. Recorded, but never descended into.</summary>
    LinkNotFollowed = 1 << 2,
    /// <summary>Another hard link to a file already counted in this scan. Contributes 0 bytes to totals.</summary>
    HardLinkDuplicate = 1 << 3,
    /// <summary>Cloud placeholder (e.g. OneDrive online-only). Never opened, as that would trigger a download.</summary>
    CloudPlaceholder = 1 << 4,
    /// <summary>The scan was cancelled before this directory was listed. Its size is unknown.</summary>
    Incomplete = 1 << 5,
    /// <summary>Listing failed for a reason other than access denied.</summary>
    Error = 1 << 6,
}

/// <summary>
/// One file or directory in a scan tree. For directories, <see cref="Size"/>, <see cref="SizeOnDisk"/>,
/// <see cref="FileCount"/> and <see cref="FolderCount"/> are totals over all descendants.
/// Children are sorted by size on disk, largest first.
/// </summary>
public sealed class FsNode
{
    public static readonly FsNode[] NoChildren = [];

    internal FsNode(string name, FsNode? parent, NodeFlags flags)
    {
        Name = name;
        Parent = parent;
        Flags = flags;
    }

    /// <summary>File or folder name. For the scan root this is the full root path.</summary>
    public string Name { get; internal set; }
    public FsNode? Parent { get; internal set; }
    public FsNode[] Children { get; internal set; } = NoChildren;
    public NodeFlags Flags { get; internal set; }
    public FileAttributes Attributes { get; internal set; }
    public uint ReparseTag { get; internal set; }

    /// <summary>Logical size in bytes (what Explorer shows as "Size").</summary>
    public long Size { get; internal set; }
    /// <summary>Allocated size in bytes, the space actually consumed on the volume.</summary>
    public long SizeOnDisk { get; internal set; }
    /// <summary>Last write time as a Windows FILETIME (UTC).</summary>
    public long LastWriteFileTime { get; internal set; }
    // Files need a file ID; directories need descendant counts. They share storage to keep nodes small
    // (a full-drive scan holds millions of nodes).
    private long _idOrFileCount;

    /// <summary>NTFS file reference number (unique per volume). Always 0 for directories.</summary>
    public long FileId
    {
        get => IsDirectory ? 0 : _idOrFileCount;
        internal set { if (!IsDirectory) _idOrFileCount = value; }
    }

    /// <summary>Number of files under this directory (all levels). Always 0 for files.</summary>
    public long FileCount
    {
        get => IsDirectory ? _idOrFileCount : 0;
        internal set { if (IsDirectory) _idOrFileCount = value; }
    }

    /// <summary>Number of folders under this directory (all levels).</summary>
    public long FolderCount { get; internal set; }

    public bool IsDirectory => (Flags & NodeFlags.Directory) != 0;
    public bool Has(NodeFlags flag) => (Flags & flag) != 0;

    public DateTime LastWriteUtc =>
        LastWriteFileTime > 0 ? DateTime.FromFileTimeUtc(LastWriteFileTime) : DateTime.MinValue;

    public string Extension => IsDirectory ? string.Empty : Path.GetExtension(Name);

    public int Depth
    {
        get
        {
            int d = 0;
            for (var n = Parent; n != null; n = n.Parent) d++;
            return d;
        }
    }

    /// <summary>Full path, built from the parent chain (paths are not stored per node to save memory).</summary>
    public string FullPath
    {
        get
        {
            if (Parent == null) return Name;
            var parts = new Stack<string>();
            for (var n = this; n != null; n = n.Parent) parts.Push(n.Name);
            var sb = new StringBuilder(parts.Pop());
            while (parts.Count > 0)
            {
                if (sb[^1] != '\\') sb.Append('\\');
                sb.Append(parts.Pop());
            }
            return sb.ToString();
        }
    }

    public override string ToString() => $"{Name} ({SizeOnDisk:N0} bytes on disk)";
}
