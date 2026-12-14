using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using StorageCleaner.Core.Util;

namespace StorageCleaner.Core.Deletion;

/// <summary>Thin Win32 wrappers used by the deletion engine. All paths are passed in <c>\\?\</c> form.</summary>
internal static partial class NativeFs
{
    public const int ERROR_FILE_NOT_FOUND = 2;
    public const int ERROR_PATH_NOT_FOUND = 3;
    public const int ERROR_ACCESS_DENIED = 5;
    public const int ERROR_SHARING_VIOLATION = 32;
    public const int ERROR_LOCK_VIOLATION = 33;
    public const int ERROR_DIR_NOT_EMPTY = 145;
    public const int ERROR_CANCELLED = 1223;

    private const uint FILE_READ_ATTRIBUTES = 0x80;
    private const uint FILE_SHARE_ALL = 0x7;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const uint MOVEFILE_DELAY_UNTIL_REBOOT = 0x4;

    [LibraryImport("kernel32.dll", EntryPoint = "DeleteFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteFileW(string path);

    [LibraryImport("kernel32.dll", EntryPoint = "RemoveDirectoryW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveDirectoryW(string path);

    [LibraryImport("kernel32.dll", EntryPoint = "SetFileAttributesW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileAttributesW(string path, uint attributes);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileAttributesW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetFileAttributesW(string path);

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileExW(string existing, string? newName, uint flags);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandleW(SafeFileHandle file, char* buffer, uint length, uint flags);

    [StructLayout(LayoutKind.Sequential, Pack = 4)] // FILETIMEs are 4-byte aligned natively
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public long CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle file, out BY_HANDLE_FILE_INFORMATION info);

    private const uint GENERIC_READ = 0x80000000;
    private const uint FILE_FLAG_SEQUENTIAL_SCAN = 0x08000000;

    /// <summary>
    /// Opens a file for reading its contents without following a reparse point at the final component, and returns
    /// its identity from the open handle (so what is read is exactly what was checked). Returns a Win32 error, or 0.
    /// </summary>
    public static int OpenForRead(string normalizedPath, out SafeFileHandle handle, out FileIdentity identity)
    {
        identity = default;
        handle = CreateFileW(PathUtil.ToExtended(normalizedPath), GENERIC_READ, FILE_SHARE_ALL, 0, OPEN_EXISTING,
            FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_SEQUENTIAL_SCAN, 0);
        if (handle.IsInvalid) return Marshal.GetLastPInvokeError();
        if (!GetFileInformationByHandle(handle, out var info))
        {
            int err = Marshal.GetLastPInvokeError();
            handle.Dispose();
            return err;
        }
        identity = new FileIdentity(info.VolumeSerialNumber, (long)(((ulong)info.FileIndexHigh << 32) | info.FileIndexLow),
            (long)(((ulong)info.FileSizeHigh << 32) | info.FileSizeLow), info.LastWriteTime, info.CreationTime,
            (int)info.NumberOfLinks, (FileAttributes)info.FileAttributes);
        return 0;
    }

    /// <summary>A file's identity and state without opening its contents (attributes access only). Returns a Win32 error, or 0.</summary>
    public static int GetIdentity(string normalizedPath, out FileIdentity identity)
    {
        identity = default;
        using var h = CreateFileW(PathUtil.ToExtended(normalizedPath), FILE_READ_ATTRIBUTES, FILE_SHARE_ALL, 0, OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, 0);
        if (h.IsInvalid) return Marshal.GetLastPInvokeError();
        if (!GetFileInformationByHandle(h, out var info)) return Marshal.GetLastPInvokeError();
        identity = new FileIdentity(info.VolumeSerialNumber, (long)(((ulong)info.FileIndexHigh << 32) | info.FileIndexLow),
            (long)(((ulong)info.FileSizeHigh << 32) | info.FileSizeLow), info.LastWriteTime, info.CreationTime,
            (int)info.NumberOfLinks, (FileAttributes)info.FileAttributes);
        return 0;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetVolumePathNameW(string path, char* volumePath, uint length);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetVolumeInformationW(string root, char* name, uint nameLength, out uint serial,
        out uint maxComponent, out uint flags, char* fsName, uint fsNameLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool DeviceIoControl(SafeFileHandle device, uint code, void* inBuffer, uint inSize,
        void* outBuffer, uint outSize, out uint returned, nint overlapped);

    /// <summary>
    /// Whether the disk holding <paramref name="normalizedPath"/> has a seek penalty (a spinning hard disk): true for
    /// HDDs, false for SSDs, null if Windows can't tell (e.g. network or some RAID/virtual disks).
    /// </summary>
    public static unsafe bool? HasSeekPenalty(string normalizedPath)
    {
        char* buf = stackalloc char[1024];
        if (!GetVolumePathNameW(PathUtil.ToExtended(normalizedPath), buf, 1024)) return null;
        string volume = new string(buf).TrimEnd('\\');
        if (volume.StartsWith(@"\\?\", StringComparison.Ordinal)) volume = volume[4..];
        if (volume.Length != 2 || volume[1] != ':') return null; // mounted folders, UNC: unknown
        using var h = CreateFileW(@"\\.\" + volume, 0, FILE_SHARE_ALL, 0, OPEN_EXISTING, 0, 0);
        if (h.IsInvalid) return null;
        // STORAGE_PROPERTY_QUERY { PropertyId = StorageDeviceSeekPenaltyProperty (7), QueryType = PropertyStandardQuery (0) }
        uint* query = stackalloc uint[3] { 7, 0, 0 };
        // DEVICE_SEEK_PENALTY_DESCRIPTOR { Version, Size, IncursSeekPenalty }
        byte* result = stackalloc byte[12];
        if (!DeviceIoControl(h, 0x2D1400 /* IOCTL_STORAGE_QUERY_PROPERTY */, query, 12, result, 12, out uint got, 0) || got < 9) return null;
        return result[8] != 0;
    }

    /// <summary>Serial number of the volume holding <paramref name="normalizedPath"/>, or null if unavailable.</summary>
    public static unsafe uint? VolumeSerial(string normalizedPath)
    {
        char* buf = stackalloc char[1024];
        if (!GetVolumePathNameW(PathUtil.ToExtended(normalizedPath), buf, 1024)) return null;
        string volume = new(buf);
        return GetVolumeInformationW(volume, null, 0, out uint serial, out _, out _, null, 0) ? serial : null;
    }

    public static int DeleteFile(string extendedPath) => DeleteFileW(extendedPath) ? 0 : Marshal.GetLastPInvokeError();
    public static int RemoveDirectory(string extendedPath) => RemoveDirectoryW(extendedPath) ? 0 : Marshal.GetLastPInvokeError();
    public static bool ClearReadOnly(string extendedPath) => SetFileAttributesW(extendedPath, 0x80 /* NORMAL */);

    /// <summary>Attributes without following a final link, or null if the path does not exist.</summary>
    public static FileAttributes? TryGetAttributes(string extendedPath)
    {
        uint a = GetFileAttributesW(extendedPath);
        return a == 0xFFFFFFFF ? null : (FileAttributes)a;
    }

    public static bool Exists(string normalizedPath) => TryGetAttributes(PathUtil.ToExtended(normalizedPath)) is not null;

    /// <summary>Schedules deletion at next restart (needs administrator rights). Returns a Win32 error or 0.</summary>
    public static int DeleteOnReboot(string extendedPath)
        => MoveFileExW(extendedPath, null, MOVEFILE_DELAY_UNTIL_REBOOT) ? 0 : Marshal.GetLastPInvokeError();

    /// <summary>Number of hard links to a file (1 for an ordinary file), or 0 if it can't be determined.</summary>
    public static int LinkCount(string normalizedPath)
    {
        using var h = CreateFileW(PathUtil.ToExtended(normalizedPath), FILE_READ_ATTRIBUTES, FILE_SHARE_ALL, 0, OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, 0);
        if (h.IsInvalid) return 0;
        return GetFileInformationByHandle(h, out var info) ? (int)info.NumberOfLinks : 0;
    }

    /// <summary>
    /// The real location of a directory after resolving every junction/symlink on the way, normalized; null if unavailable.
    /// Used to detect a folder being swapped for a link between confirmation and deletion.
    /// </summary>
    public static unsafe string? FinalPath(string normalizedDirectory)
    {
        using var h = CreateFileW(PathUtil.ToExtended(normalizedDirectory), FILE_READ_ATTRIBUTES, FILE_SHARE_ALL, 0, OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS, 0);
        if (h.IsInvalid) return null;
        var buffer = new char[1024];
        while (true)
        {
            uint n;
            fixed (char* p = buffer) n = GetFinalPathNameByHandleW(h, p, (uint)buffer.Length, 0);
            if (n == 0) return null;
            if (n < buffer.Length)
            {
                try { return PathUtil.Normalize(new string(buffer, 0, (int)n)); }
                catch (ArgumentException) { return null; }
            }
            buffer = new char[n + 1];
        }
    }

    public static string Message(int win32Error) => win32Error switch
    {
        ERROR_ACCESS_DENIED => "Access denied. Administrator rights or ownership may be required.",
        ERROR_SHARING_VIOLATION or ERROR_LOCK_VIOLATION => "The file is in use by another program.",
        ERROR_DIR_NOT_EMPTY => "The folder is not empty (some items inside could not be removed).",
        ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND => "It no longer exists.",
        _ => new System.ComponentModel.Win32Exception(win32Error).Message,
    };
}

/// <summary>A file's identity and state as read from an open handle.</summary>
public readonly record struct FileIdentity(uint VolumeSerial, long FileId, long Size, long LastWriteFileTime,
    long CreationFileTime, int Links, FileAttributes Attributes);
