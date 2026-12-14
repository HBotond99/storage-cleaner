using System.Runtime.InteropServices;
using StorageCleaner.Core.Scanning;
using StorageCleaner.Core.Util;

namespace StorageCleaner.Core.Deletion;

internal sealed class TreeDeleteResult
{
    public long BytesFreed;
    public int FilesDeleted;
    public int FoldersDeleted;
    public bool RootRemoved;
    public bool Cancelled;
    public List<(string Path, int Error)> Failures { get; } = [];
}

/// <summary>
/// Permanent deletion with strict link handling. Junctions, symbolic links and mount points are removed as links
/// (RemoveDirectory / DeleteFile on the link itself) and are never traversed, so nothing outside the selected
/// folder can be affected. Works with paths longer than MAX_PATH. Continues past failures and reports each one.
/// </summary>
internal static unsafe class SafeTreeDeleter
{
    public static TreeDeleteResult Delete(string normalizedPath, bool isDirectory, CancellationToken ct)
    {
        var result = new TreeDeleteResult();
        string ext = PathUtil.ToExtended(normalizedPath);
        var attrs = NativeFs.TryGetAttributes(ext);
        if (attrs is null)
        {
            result.Failures.Add((normalizedPath, NativeFs.ERROR_FILE_NOT_FOUND));
            return result;
        }

        bool isDir = (attrs.Value & FileAttributes.Directory) != 0;
        bool isReparse = (attrs.Value & FileAttributes.ReparsePoint) != 0;
        if (isDir != isDirectory)
        {
            result.Failures.Add((normalizedPath, NativeFs.ERROR_PATH_NOT_FOUND));
            return result;
        }

        if (!isDir)
        {
            // A single file (or file symlink: DeleteFile removes the link, not its target).
            // BytesFreed for a single file is filled in by the caller from the verified scan size.
            int err = DeleteOneFile(ext, attrs.Value);
            if (err == 0) { result.FilesDeleted = 1; result.RootRemoved = true; }
            else result.Failures.Add((normalizedPath, err));
            return result;
        }

        if (isReparse)
        {
            // A link selected directly: remove the link, never its target.
            int err = NativeFs.RemoveDirectory(ext);
            if (err == 0) result.RootRemoved = true;
            else result.Failures.Add((normalizedPath, err));
            return result;
        }

        DeleteTree(normalizedPath, result, ct);
        result.RootRemoved = !NativeFs.Exists(normalizedPath);
        return result;
    }

    private static int DeleteOneFile(string ext, FileAttributes attrs)
    {
        if ((attrs & FileAttributes.ReadOnly) != 0) NativeFs.ClearReadOnly(ext);
        return NativeFs.DeleteFile(ext);
    }

    private static void DeleteTree(string root, TreeDeleteResult result, CancellationToken ct)
    {
        byte* buffer = (byte*)NativeMemory.AlignedAlloc(NtDirectoryEnumerator.BufferSize, 8);
        var entries = new List<RawEntry>(256);
        var failedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // dirs with a failure somewhere inside
        try
        {
            var stack = new Stack<(string Path, bool ChildrenDone)>();
            stack.Push((root, false));
            while (stack.Count > 0)
            {
                var (dir, childrenDone) = stack.Pop();
                string dirExt = PathUtil.ToExtended(dir);

                if (childrenDone)
                {
                    int err = NativeFs.RemoveDirectory(dirExt);
                    if (err == 0) result.FoldersDeleted++;
                    else if (!(err == NativeFs.ERROR_DIR_NOT_EMPTY && failedDirs.Contains(dir)))
                    {
                        result.Failures.Add((dir, err));
                        MarkFailed(dir, root, failedDirs);
                    }
                    else MarkFailed(dir, root, failedDirs);
                    continue;
                }

                if (ct.IsCancellationRequested)
                {
                    result.Cancelled = true;
                    return;
                }

                stack.Push((dir, true));
                entries.Clear();
                int listErr = NtDirectoryEnumerator.Enumerate(dir, buffer, NtDirectoryEnumerator.BufferSize, entries, openReparsePoint: true);
                if (listErr != 0)
                {
                    result.Failures.Add((dir, listErr));
                    MarkFailed(dir, root, failedDirs);
                    continue;
                }

                foreach (var e in entries)
                {
                    string full = Path.Join(dir, e.Name);
                    string fullExt = PathUtil.ToExtended(full);
                    bool isDir = (e.Attributes & FileAttributes.Directory) != 0;
                    bool isReparse = (e.Attributes & FileAttributes.ReparsePoint) != 0;

                    if (isDir && isReparse && Scanner.IsNameSurrogate(e.ReparseTag))
                    {
                        // Junction / directory symlink / mount point: remove the link only.
                        int err = NativeFs.RemoveDirectory(fullExt);
                        if (err != 0) { result.Failures.Add((full, err)); MarkFailed(dir, root, failedDirs); }
                    }
                    else if (isDir)
                    {
                        stack.Push((full, false));
                    }
                    else
                    {
                        int err = DeleteOneFile(fullExt, e.Attributes);
                        if (err == 0)
                        {
                            result.FilesDeleted++;
                            result.BytesFreed += e.AllocationSize;
                        }
                        else
                        {
                            result.Failures.Add((full, err));
                            MarkFailed(dir, root, failedDirs);
                        }
                    }
                }
            }
        }
        finally
        {
            NativeMemory.AlignedFree(buffer);
        }
    }

    /// <summary>Marks <paramref name="dir"/> and its ancestors (up to the root) so "not empty" isn't reported twice.</summary>
    private static void MarkFailed(string dir, string root, HashSet<string> failedDirs)
    {
        for (string? d = dir; d != null && PathUtil.IsSameOrUnder(d, root); d = Path.GetDirectoryName(d))
            if (!failedDirs.Add(d)) break;
    }
}
