using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using StorageCleaner.Core.Util;

namespace StorageCleaner.Core.Scanning;

/// <summary>One raw directory entry as returned by the kernel.</summary>
internal readonly record struct RawEntry(
    string Name,
    FileAttributes Attributes,
    uint ReparseTag,
    long Size,
    long AllocationSize,
    long LastWriteTime,
    long FileId);

/// <summary>
/// Lists a directory with <c>NtQueryDirectoryFile(FileIdFullDirectoryInformation)</c>. A single kernel call
/// returns a whole batch of entries including allocated size and file ID, so no per-file metadata
/// calls are needed.
/// </summary>
internal static unsafe partial class NtDirectoryEnumerator
{
    public const int BufferSize = 128 * 1024;

    private const uint FILE_LIST_DIRECTORY = 0x0001;
    private const uint FILE_SHARE_ALL = 0x1 | 0x2 | 0x4;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const int FileIdFullDirectoryInformation = 38;

    private const uint STATUS_SUCCESS = 0;
    private const uint STATUS_NO_MORE_FILES = 0x80000006;
    private const uint STATUS_NO_SUCH_FILE = 0xC000000F;

    // FILE_ID_FULL_DIR_INFORMATION field offsets (x64 and x86 identical: all fields are fixed-size).
    private const int OffNextEntry = 0;
    private const int OffLastWriteTime = 24;
    private const int OffEndOfFile = 40;
    private const int OffAllocationSize = 48;
    private const int OffFileAttributes = 56;
    private const int OffFileNameLength = 60;
    private const int OffEaSize = 64;          // holds the reparse tag for reparse points
    private const int OffFileId = 72;
    private const int OffFileName = 80;

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_STATUS_BLOCK
    {
        public nint Status;
        public nint Information;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("ntdll.dll")]
    private static partial uint NtQueryDirectoryFile(
        SafeFileHandle fileHandle, nint evt, nint apcRoutine, nint apcContext,
        out IO_STATUS_BLOCK ioStatus, void* buffer, uint length, int infoClass,
        [MarshalAs(UnmanagedType.U1)] bool returnSingleEntry, nint fileName,
        [MarshalAs(UnmanagedType.U1)] bool restartScan);

    [LibraryImport("ntdll.dll")]
    private static partial int RtlNtStatusToDosError(uint status);

    /// <summary>
    /// Appends the entries of <paramref name="normalizedPath"/> (excluding "." and "..") to <paramref name="into"/>.
    /// Returns 0 on success or a Win32 error code. <paramref name="openReparsePoint"/> must be true for every
    /// directory except an explicitly chosen scan root, so a link can never be traversed by accident.
    /// </summary>
    public static int Enumerate(string normalizedPath, byte* buffer, int bufferLength, List<RawEntry> into, bool openReparsePoint = true)
    {
        using var handle = CreateFile(
            PathUtil.ToExtended(normalizedPath.EndsWith('\\') ? normalizedPath : normalizedPath + "\\"),
            FILE_LIST_DIRECTORY, FILE_SHARE_ALL, 0, OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | (openReparsePoint ? FILE_FLAG_OPEN_REPARSE_POINT : 0), 0);
        if (handle.IsInvalid)
            return Marshal.GetLastPInvokeError();

        bool first = true;
        while (true)
        {
            uint status = NtQueryDirectoryFile(handle, 0, 0, 0, out _, buffer, (uint)bufferLength,
                FileIdFullDirectoryInformation, false, 0, first);
            first = false;
            if (status == STATUS_NO_MORE_FILES || status == STATUS_NO_SUCH_FILE)
                return 0;
            if (status != STATUS_SUCCESS)
                return RtlNtStatusToDosError(status);

            byte* p = buffer;
            while (true)
            {
                int nameChars = (int)(*(uint*)(p + OffFileNameLength) / 2);
                var nameSpan = new ReadOnlySpan<char>(p + OffFileName, nameChars);
                bool isDots = nameSpan is "." or "..";
                if (!isDots)
                {
                    var attrs = (FileAttributes)(*(uint*)(p + OffFileAttributes));
                    into.Add(new RawEntry(
                        new string(nameSpan),
                        attrs,
                        (attrs & FileAttributes.ReparsePoint) != 0 ? *(uint*)(p + OffEaSize) : 0,
                        *(long*)(p + OffEndOfFile),
                        *(long*)(p + OffAllocationSize),
                        *(long*)(p + OffLastWriteTime),
                        *(long*)(p + OffFileId)));
                }

                uint next = *(uint*)(p + OffNextEntry);
                if (next == 0) break;
                p += next;
            }
        }
    }
}
