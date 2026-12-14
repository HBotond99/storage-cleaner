using System.IO.Enumeration;

namespace StorageCleaner.Core.Scanning;

public sealed record SearchCriteria
{
    /// <summary>Name filter: plain text matches anywhere in the name; <c>*</c> and <c>?</c> act as wildcards.</summary>
    public string? Name { get; init; }
    /// <summary>Restrict to one category. <see cref="FileCategory.Folder"/> returns folders only.</summary>
    public FileCategory? Category { get; init; }
    public long MinSize { get; init; }
    public long MaxSize { get; init; } = long.MaxValue;
    /// <summary>Text that must appear in the containing folder's path.</summary>
    public string? Location { get; init; }
    /// <summary>Only items last modified before this time (UTC).</summary>
    public DateTime? ModifiedBefore { get; init; }

    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(Name) && Category is null && MinSize <= 0 && MaxSize == long.MaxValue
        && string.IsNullOrWhiteSpace(Location) && ModifiedBefore is null;
}

public sealed record SearchResults(
    IReadOnlyList<FsNode> Items,
    long MatchCount,
    long MatchingFileBytes,
    bool Truncated);

/// <summary>Recursive search over a scan tree. Returns the largest matches first.</summary>
public static class TreeSearch
{
    public static SearchResults Find(FsNode root, SearchCriteria criteria, int maxResults, CancellationToken ct = default)
    {
        string? name = string.IsNullOrWhiteSpace(criteria.Name) ? null : criteria.Name.Trim();
        bool wildcard = name is not null && name.AsSpan().IndexOfAny('*', '?') >= 0;
        string? location = string.IsNullOrWhiteSpace(criteria.Location) ? null : criteria.Location.Trim();
        long modifiedBefore = criteria.ModifiedBefore?.ToFileTimeUtc() ?? long.MaxValue;
        // Folders only make sense as results when filtering by name or explicitly by the Folder category.
        bool includeFolders = criteria.Category == FileCategory.Folder || (criteria.Category is null && name is not null);
        bool includeFiles = criteria.Category != FileCategory.Folder;

        var heap = new PriorityQueue<FsNode, long>(maxResults + 1);
        long count = 0, fileBytes = 0;

        // Depth-first walk carrying each directory's path, so location checks never rebuild paths.
        var stack = new Stack<(FsNode Dir, string Path)>();
        stack.Push((root, root.FullPath));
        int visited = 0;
        while (stack.Count > 0)
        {
            var (dir, dirPath) = stack.Pop();
            bool locationOk = location is null || dirPath.Contains(location, StringComparison.OrdinalIgnoreCase);

            foreach (var n in dir.Children)
            {
                if ((++visited & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();

                if (n.IsDirectory && n.Children.Length > 0)
                    stack.Push((n, Path.Join(dirPath, n.Name)));

                if (!locationOk) continue;
                if (n.IsDirectory ? !includeFolders : !includeFiles) continue;
                if (n.SizeOnDisk < criteria.MinSize || n.SizeOnDisk > criteria.MaxSize) continue;
                if (n.LastWriteFileTime >= modifiedBefore) continue;
                if (!n.IsDirectory && criteria.Category is { } cat && FileCategories.Of(n) != cat) continue;
                if (name is not null && !(wildcard
                        ? FileSystemName.MatchesSimpleExpression(name, n.Name, ignoreCase: true)
                        : n.Name.Contains(name, StringComparison.OrdinalIgnoreCase)))
                    continue;

                count++;
                if (!n.IsDirectory && !n.Has(NodeFlags.HardLinkDuplicate)) fileBytes += n.SizeOnDisk;
                if (heap.Count < maxResults) heap.Enqueue(n, n.SizeOnDisk);
                else if (heap.TryPeek(out _, out long min) && n.SizeOnDisk > min) heap.EnqueueDequeue(n, n.SizeOnDisk);
            }
        }

        var items = new List<FsNode>(heap.Count);
        while (heap.Count > 0) items.Add(heap.Dequeue());
        items.Reverse();
        return new SearchResults(items, count, fileBytes, count > items.Count);
    }
}
