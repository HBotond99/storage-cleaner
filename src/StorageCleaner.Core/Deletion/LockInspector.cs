using System.Runtime.InteropServices;
using System.Text;

namespace StorageCleaner.Core.Deletion;

/// <summary>Finds which processes hold files open, using the Windows Restart Manager.</summary>
public static class LockInspector
{
    private const int CCH_RM_SESSION_KEY = 32;
    private const int ERROR_MORE_DATA = 234;

    /// <summary>"Name (PID n)" for each process that has any of <paramref name="files"/> open. Empty if none or unknown.</summary>
    public static IReadOnlyList<string> FindLockingProcesses(IEnumerable<string> files)
    {
        var list = files.Distinct(StringComparer.OrdinalIgnoreCase).Take(1000).ToArray();
        if (list.Length == 0) return [];

        var key = new StringBuilder(CCH_RM_SESSION_KEY + 1);
        if (RmStartSession(out uint session, 0, key) != 0) return [];
        try
        {
            if (RmRegisterResources(session, (uint)list.Length, list, 0, null, 0, null) != 0) return [];
            uint needed = 0, count = 0, reasons = 0;
            int rc = RmGetList(session, out needed, ref count, null, ref reasons);
            if (rc == 0) return [];
            if (rc != ERROR_MORE_DATA) return [];
            var infos = new RM_PROCESS_INFO[needed];
            count = needed;
            if (RmGetList(session, out needed, ref count, infos, ref reasons) != 0) return [];
            return infos.Take((int)count)
                .Select(i => $"{(string.IsNullOrWhiteSpace(i.strAppName) ? "Unknown program" : i.strAppName)} (PID {i.Process.dwProcessId})")
                .Distinct()
                .ToList();
        }
        finally
        {
            RmEndSession(session);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string strServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint session, int flags, StringBuilder key);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint nFiles, string[] files, uint nApps,
        [In] RM_UNIQUE_PROCESS[]? apps, uint nServices, string[]? services);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] RM_PROCESS_INFO[]? infos, ref uint rebootReasons);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);
}
