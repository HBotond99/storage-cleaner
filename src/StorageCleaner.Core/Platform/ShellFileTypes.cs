using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace StorageCleaner.Core.Platform;

/// <summary>Windows' own file type names ("MP4 Video File", "Application"), cached per extension.</summary>
public static class ShellFileTypes
{
    private static readonly ConcurrentDictionary<string, string> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static string TypeNameFor(string fileName, bool isDirectory)
    {
        if (isDirectory) return FolderTypeName.Value;
        string ext = Path.GetExtension(fileName);
        if (string.IsNullOrEmpty(ext)) return "File";
        return Cache.GetOrAdd(ext, Lookup);
    }

    private static readonly Lazy<string> FolderTypeName = new(() =>
    {
        const uint SHGFI_TYPENAME = 0x400, SHGFI_USEFILEATTRIBUTES = 0x10, FILE_ATTRIBUTE_DIRECTORY = 0x10;
        var info = new SHFILEINFO();
        nint ok = SHGetFileInfo("folder", FILE_ATTRIBUTE_DIRECTORY, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(),
            SHGFI_TYPENAME | SHGFI_USEFILEATTRIBUTES);
        return ok != 0 && !string.IsNullOrWhiteSpace(info.szTypeName) ? info.szTypeName : "File folder";
    });

    private static string Lookup(string ext)
    {
        const uint SHGFI_TYPENAME = 0x400, SHGFI_USEFILEATTRIBUTES = 0x10;
        const uint FILE_ATTRIBUTE_NORMAL = 0x80;
        var info = new SHFILEINFO();
        // USEFILEATTRIBUTES: Windows answers from the registry only and never touches a real file.
        nint ok = SHGetFileInfo("x" + ext, FILE_ATTRIBUTE_NORMAL, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(),
            SHGFI_TYPENAME | SHGFI_USEFILEATTRIBUTES);
        return ok != 0 && !string.IsNullOrWhiteSpace(info.szTypeName)
            ? info.szTypeName
            : ext.TrimStart('.').ToUpperInvariant() + " File";
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public nint hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfo(string path, uint attributes, ref SHFILEINFO info, uint size, uint flags);
}
