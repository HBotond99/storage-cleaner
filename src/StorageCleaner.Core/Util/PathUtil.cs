namespace StorageCleaner.Core.Util;

/// <summary>Path normalisation and containment checks. All comparisons are case-insensitive (Windows semantics).</summary>
public static class PathUtil
{
    private const string ExtendedPrefix = @"\\?\";
    private const string ExtendedUncPrefix = @"\\?\UNC\";

    /// <summary>
    /// Returns a canonical full path: no extended-length prefix, no trailing separator
    /// (except for a drive root such as <c>C:\</c>).
    /// </summary>
    public static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.StartsWith(ExtendedUncPrefix, StringComparison.OrdinalIgnoreCase))
            path = @"\\" + path[ExtendedUncPrefix.Length..];
        else if (path.StartsWith(ExtendedPrefix, StringComparison.Ordinal))
            path = path[ExtendedPrefix.Length..];

        path = Path.GetFullPath(path.Replace('/', '\\'));
        var root = Path.GetPathRoot(path) ?? string.Empty;
        if (path.Length > root.Length)
            path = path.TrimEnd('\\');
        else if (!path.EndsWith('\\'))
            path += '\\';
        return path;
    }

    /// <summary>True when <paramref name="path"/> equals <paramref name="root"/> or lies anywhere inside it. Both must be normalized.</summary>
    public static bool IsSameOrUnder(string path, string root)
    {
        if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
            return true;
        if (root.EndsWith('\\'))
            return path.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        return path.Length > root.Length
            && path[root.Length] == '\\'
            && path.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsStrictlyUnder(string path, string root)
        => !string.Equals(path, root, StringComparison.OrdinalIgnoreCase) && IsSameOrUnder(path, root);

    /// <summary>True for a volume root like <c>C:\</c> or <c>\\server\share\</c>.</summary>
    public static bool IsVolumeRoot(string normalizedPath)
        => string.Equals(Path.GetPathRoot(normalizedPath), normalizedPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>Converts a normalized path to the <c>\\?\</c> form so Win32 APIs accept paths longer than MAX_PATH.</summary>
    public static string ToExtended(string normalizedPath)
    {
        if (normalizedPath.StartsWith(ExtendedPrefix, StringComparison.Ordinal))
            return normalizedPath;
        if (normalizedPath.StartsWith(@"\\", StringComparison.Ordinal))
            return ExtendedUncPrefix + normalizedPath[2..];
        return ExtendedPrefix + normalizedPath;
    }
}
