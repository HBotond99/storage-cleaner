using System.Runtime.InteropServices;

namespace StorageCleaner.Core.Deletion;

public sealed record RecycleBinInfo(long Bytes, long Items);

public sealed record EmptyRecycleBinResult(bool Succeeded, RecycleBinInfo Before, RecycleBinInfo After, long FreeSpaceDelta, string Message);

/// <summary>Size of the Recycle Bin, and emptying it (after the user has confirmed in the app).</summary>
public static class RecycleBin
{
    private const uint SHERB_NOCONFIRMATION = 0x1, SHERB_NOPROGRESSUI = 0x2, SHERB_NOSOUND = 0x4;

    /// <summary>Recycle Bin contents for all drives, or one drive root such as <c>C:\</c>.</summary>
    public static RecycleBinInfo Query(string? driveRoot = null)
    {
        var info = new SHQUERYRBINFO { cbSize = (uint)Marshal.SizeOf<SHQUERYRBINFO>() };
        int hr = SHQueryRecycleBinW(driveRoot, ref info);
        return hr < 0 ? new RecycleBinInfo(0, 0) : new RecycleBinInfo(info.i64Size, info.i64NumItems);
    }

    /// <summary>
    /// Permanently deletes everything in the Recycle Bin (all drives). Call only after explicit user confirmation.
    /// The result is verified by querying the bin again and measuring free space.
    /// </summary>
    public static EmptyRecycleBinResult Empty()
    {
        var before = Query();
        var drives = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).ToList();
        long freeBefore = drives.Sum(d => d.AvailableFreeSpace);

        int hr = SHEmptyRecycleBinW(0, null, SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND);

        var after = Query();
        long freeAfter = drives.Sum(d => { try { return d.AvailableFreeSpace; } catch (IOException) { return 0; } });
        bool ok = after.Items == 0;
        string message = ok
            ? before.Items == 0 ? "The Recycle Bin was already empty." : "The Recycle Bin was emptied."
            : $"The Recycle Bin still holds {after.Items:N0} items (some may be in use or protected). Windows returned 0x{hr:X8}.";
        return new EmptyRecycleBinResult(ok, before, after, freeAfter - freeBefore, message);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public uint cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string? rootPath, ref SHQUERYRBINFO info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBinW(nint hwnd, string? rootPath, uint flags);
}
