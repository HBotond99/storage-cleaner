using StorageCleaner.Core.Util;

namespace StorageCleaner.Core.Safety;

public enum SafetyLevel
{
    /// <summary>Ordinary user data.</summary>
    Normal,
    /// <summary>Deletable, but the user must explicitly acknowledge a warning.</summary>
    Caution,
    /// <summary>Never deletable from this app.</summary>
    Blocked,
}

public sealed record SafetyVerdict(SafetyLevel Level, string Reason, string? Advice = null)
{
    public static readonly SafetyVerdict Normal = new(SafetyLevel.Normal, "Ordinary file or folder.");
}

/// <summary>Well-known locations that the policy protects. All paths are normalized.</summary>
public sealed record KnownLocations
{
    public required string WindowsDir { get; init; }
    public required string ProgramFiles { get; init; }
    public required string ProgramFilesX86 { get; init; }
    public required string ProgramData { get; init; }
    public required string UsersRoot { get; init; }
    public required string UserProfile { get; init; }
    public required string AppDataRoaming { get; init; }
    public required string AppDataLocal { get; init; }
    public required string UserTemp { get; init; }
    public required string ApplicationDir { get; init; }
    /// <summary>Desktop, Documents, Downloads, Pictures, Music, Videos: the folders themselves are protected, their contents are not.</summary>
    public required IReadOnlyList<string> UserShellFolders { get; init; }

    public static KnownLocations Current()
    {
        static string N(string p) => PathUtil.Normalize(p);
        static string F(Environment.SpecialFolder f) => Environment.GetFolderPath(f, Environment.SpecialFolderOption.DoNotVerify);

        string profile = N(F(Environment.SpecialFolder.UserProfile));
        string? downloads = TryGetDownloads();
        var shell = new List<string>
        {
            N(F(Environment.SpecialFolder.DesktopDirectory)),
            N(F(Environment.SpecialFolder.MyDocuments)),
            N(F(Environment.SpecialFolder.MyPictures)),
            N(F(Environment.SpecialFolder.MyMusic)),
            N(F(Environment.SpecialFolder.MyVideos)),
            N(Path.Join(profile, "Downloads")),
        };
        if (downloads != null) shell.Add(N(downloads));

        return new KnownLocations
        {
            WindowsDir = N(F(Environment.SpecialFolder.Windows)),
            ProgramFiles = N(F(Environment.SpecialFolder.ProgramFiles)),
            ProgramFilesX86 = N(F(Environment.SpecialFolder.ProgramFilesX86)),
            ProgramData = N(F(Environment.SpecialFolder.CommonApplicationData)),
            UsersRoot = N(Path.GetDirectoryName(profile) ?? profile),
            UserProfile = profile,
            AppDataRoaming = N(F(Environment.SpecialFolder.ApplicationData)),
            AppDataLocal = N(F(Environment.SpecialFolder.LocalApplicationData)),
            UserTemp = N(Path.GetTempPath()),
            ApplicationDir = N(AppContext.BaseDirectory),
            UserShellFolders = shell.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        };
    }

    private static string? TryGetDownloads()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders");
            return key?.GetValue("{374DE290-123F-4565-9164-39C4925E467B}") as string;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// The single authority on whether a path may be deleted. Every deletion request is evaluated here
/// when it is planned, and again immediately before it executes.
/// </summary>
public sealed class SafetyPolicy
{
    private static readonly string[] VolumeRootSystemFolders =
    [
        "System Volume Information", "$Recycle.Bin", "Recovery", "Boot", "EFI", "$WinREAgent",
        "Config.Msi", "$SysReset", "$Windows.~BT", "$Windows.~WS", "$GetCurrent", "OneDriveTemp",
    ];

    private static readonly Dictionary<string, string> VolumeRootSystemFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pagefile.sys"] = "Change the paging file size in System Properties → Advanced → Performance → Virtual memory.",
        ["swapfile.sys"] = "Managed by Windows; it shrinks automatically.",
        ["hiberfil.sys"] = "Run 'powercfg /h off' in an elevated terminal to disable hibernation and remove it.",
        ["DumpStack.log"] = "Managed by Windows.",
        ["DumpStack.log.tmp"] = "Managed by Windows.",
        ["bootmgr"] = "Required to start Windows.",
        ["BOOTNXT"] = "Required to start Windows.",
    };

    private static readonly HashSet<string> ProgramExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".sys", ".msi", ".msix", ".drv", ".ocx", ".cpl", ".efi", ".mui",
    };

    private readonly KnownLocations _loc;
    private readonly List<string> _extraCautionRoots = [];
    private List<string> _appRoots = []; // registered install folders, replaced whenever the app list is reloaded
    private List<string> _userProtected = []; // folders the user protected in Settings
    private readonly string _windowsApps;
    private readonly string _windowsTemp;

    public SafetyPolicy(KnownLocations locations)
    {
        _loc = locations;
        _windowsApps = Path.Join(locations.ProgramFiles, "WindowsApps");
        _windowsTemp = Path.Join(locations.WindowsDir, "Temp");
    }

    public static SafetyPolicy CreateDefault() => new(KnownLocations.Current());

    public KnownLocations Locations => _loc;

    /// <summary>Replaces the folders the user protected in Settings: they and everything in them are never deleted.</summary>
    public void SetUserProtectedFolders(IEnumerable<string> folders)
    {
        var list = new List<string>();
        foreach (var f in folders)
        {
            if (string.IsNullOrWhiteSpace(f)) continue;
            try { list.Add(PathUtil.Normalize(f)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        lock (_extraCautionRoots) _userProtected = list;
    }

    public IReadOnlyList<string> UserProtectedFolders { get { lock (_extraCautionRoots) return _userProtected.ToList(); } }

    /// <summary>Replaces the set of installed applications' folders (caution: uninstall instead of deleting).</summary>
    public void SetApplicationRoots(IEnumerable<string> roots)
    {
        var list = new List<string>();
        foreach (var r in roots)
        {
            if (string.IsNullOrWhiteSpace(r)) continue;
            try { list.Add(PathUtil.Normalize(r)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        lock (_extraCautionRoots) _appRoots = list;
    }

    private bool InExtraCautionRoot(string normalizedPath)
    {
        lock (_extraCautionRoots)
            return _extraCautionRoots.Any(r => PathUtil.IsSameOrUnder(normalizedPath, r))
                || _appRoots.Any(r => PathUtil.IsSameOrUnder(normalizedPath, r));
    }

    /// <summary>Adds folders that need a caution warning (kept until the policy is recreated).</summary>
    public void AddCautionRoots(IEnumerable<string> roots)
    {
        lock (_extraCautionRoots)
        {
            foreach (var r in roots)
            {
                if (string.IsNullOrWhiteSpace(r)) continue;
                try { _extraCautionRoots.Add(PathUtil.Normalize(r)); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
            }
        }
    }

    /// <summary>
    /// True if the path is somewhere programs or Windows expect their files to stay where they are: the Windows folder,
    /// Program Files, ProgramData, AppData, Store packages, an installed application's folder, a Windows-managed
    /// folder at a drive root, or another user's profile. Used to warn about duplicates (keep all copies there).
    /// </summary>
    public bool IsApplicationOrSystemArea(string path)
    {
        string p;
        try { p = PathUtil.Normalize(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return true; }
        string volume = Path.GetPathRoot(p)!;
        string relative = p[volume.Length..];
        int sep = relative.IndexOf('\\');
        string topName = sep < 0 ? relative : relative[..sep];
        if (VolumeRootSystemFolders.Any(f => f.Equals(topName, StringComparison.OrdinalIgnoreCase))) return true;
        if (PathUtil.IsSameOrUnder(p, _loc.ApplicationDir)) return true;
        lock (_extraCautionRoots)
            if (_userProtected.Any(r => PathUtil.IsSameOrUnder(p, r))) return true;
        if (InExtraCautionRoot(p)) return true;
        // The user's temp folder holds ordinary files even though it sits inside AppData.
        if (PathUtil.IsStrictlyUnder(p, _loc.UserTemp)) return false;
        string[] areas =
        [
            _loc.WindowsDir, _loc.ProgramFiles, _loc.ProgramFilesX86, _loc.ProgramData, _loc.AppDataLocal,
            _loc.AppDataRoaming, Path.Join(_loc.UserProfile, "AppData"), _windowsApps,
        ];
        if (areas.Any(a => PathUtil.IsSameOrUnder(p, a))) return true;
        return PathUtil.IsStrictlyUnder(p, _loc.UsersRoot) && !PathUtil.IsSameOrUnder(p, _loc.UserProfile);
    }

    public SafetyVerdict Evaluate(string path, bool isDirectory)
    {
        string p;
        try { p = PathUtil.Normalize(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new SafetyVerdict(SafetyLevel.Blocked, "The path is not valid.");
        }

        // 1. Volume roots and Windows-managed items at the root of any volume.
        if (PathUtil.IsVolumeRoot(p))
            return Block("This is the root of a drive.", "Delete individual folders instead.");

        string volume = Path.GetPathRoot(p)!;
        string relative = p[volume.Length..];
        int sep = relative.IndexOf('\\');
        string topName = sep < 0 ? relative : relative[..sep];
        if (VolumeRootSystemFolders.Any(f => f.Equals(topName, StringComparison.OrdinalIgnoreCase)))
            return Block($"'{topName}' is managed by Windows.",
                "Use Windows Disk Cleanup (cleanmgr) or Settings → System → Storage → Temporary files to reclaim this space.");
        if (sep < 0 && !isDirectory && VolumeRootSystemFiles.TryGetValue(topName, out var advice))
            return Block($"'{topName}' is a Windows system file.", advice);

        // 2. This application itself.
        if (PathUtil.IsSameOrUnder(p, _loc.ApplicationDir))
            return Block("This is Storage Cleaner's own program folder.");

        // 2b. Folders the user protected in Settings, and folders containing them.
        List<string> userProtected;
        lock (_extraCautionRoots) userProtected = _userProtected;
        foreach (var prot in userProtected)
        {
            if (PathUtil.IsSameOrUnder(p, prot))
                return Block("You protected this folder in Settings.", "Remove it from the protected folders in Settings to delete here.");
            if (PathUtil.IsStrictlyUnder(prot, p))
                return Block($"This folder contains {prot}, which you protected in Settings.");
        }

        // 3. Folders that contain protected locations (deleting them would take the protected location along).
        foreach (var (prot, label) in ProtectedLocations())
        {
            if (PathUtil.IsStrictlyUnder(prot, p))
                return Block($"This folder contains {label}.");
        }

        // 4. Windows directory (with a narrower rule for Windows\Temp contents).
        if (PathUtil.IsStrictlyUnder(p, _windowsTemp))
            return Caution("Temporary files used by Windows and installers. Files in use will be skipped.");
        if (PathUtil.IsSameOrUnder(p, _loc.WindowsDir))
            return Block("Part of the Windows operating system.",
                "Use Disk Cleanup ('Clean up system files') or 'DISM /Online /Cleanup-Image /StartComponentCleanup' to reduce the Windows folder safely.");

        // 5. Store app packages.
        if (PathUtil.IsSameOrUnder(p, _windowsApps))
            return Block("Microsoft Store app packages.", "Uninstall the app instead (Storage Cleaner's Apps page).");

        // 6. The protected folders themselves.
        foreach (var (prot, label) in ProtectedLocations())
        {
            if (string.Equals(p, prot, StringComparison.OrdinalIgnoreCase))
                return Block($"This is {label}. Windows and applications expect it to exist.",
                    "You can delete items inside it instead.");
        }
        foreach (var shell in _loc.UserShellFolders)
        {
            if (string.Equals(p, shell, StringComparison.OrdinalIgnoreCase))
                return Block("This is a standard Windows user folder. Windows expects it to exist.",
                    "You can delete items inside it instead.");
        }

        // 7. Temp folder contents are ordinary.
        if (PathUtil.IsStrictlyUnder(p, _loc.UserTemp))
            return new SafetyVerdict(SafetyLevel.Normal, "Temporary files.");

        // 8. Caution areas.
        if (PathUtil.IsStrictlyUnder(p, _loc.UsersRoot) && !PathUtil.IsSameOrUnder(p, _loc.UserProfile))
            return Caution("This belongs to another user account on this PC.");
        if (PathUtil.IsStrictlyUnder(p, _loc.ProgramFiles) || PathUtil.IsStrictlyUnder(p, _loc.ProgramFilesX86))
            return Caution("Installed program files. Removing them can break the program.",
                "Uninstall the program instead (Storage Cleaner's Apps page).");
        if (PathUtil.IsStrictlyUnder(p, _loc.ProgramData))
            return Caution("Shared application data. Programs may stop working or lose settings.");
        if (PathUtil.IsStrictlyUnder(p, _loc.AppDataLocal) || PathUtil.IsStrictlyUnder(p, _loc.AppDataRoaming)
            || PathUtil.IsStrictlyUnder(p, Path.Join(_loc.UserProfile, "AppData")))
            return Caution("Application data and settings. Programs may lose settings, caches or saved data.");

        if (InExtraCautionRoot(p))
            return Caution("Inside an installed application's folder.", "Uninstall the program instead (Storage Cleaner's Apps page).");

        if (!isDirectory && ProgramExtensions.Contains(Path.GetExtension(p)))
            return Caution("This is a program or system component file.");

        return SafetyVerdict.Normal;
    }

    private IEnumerable<(string Path, string Label)> ProtectedLocations()
    {
        yield return (_loc.WindowsDir, "the Windows folder");
        yield return (_loc.ProgramFiles, "the Program Files folder");
        yield return (_loc.ProgramFilesX86, "the Program Files (x86) folder");
        yield return (_loc.ProgramData, "the ProgramData folder");
        yield return (_loc.UsersRoot, "the Users folder");
        yield return (_loc.UserProfile, "your user profile");
        yield return (_loc.AppDataRoaming, "your AppData\\Roaming folder");
        yield return (_loc.AppDataLocal, "your AppData\\Local folder");
        yield return (_loc.ApplicationDir, "Storage Cleaner itself");
    }

    private static SafetyVerdict Block(string reason, string? advice = null) => new(SafetyLevel.Blocked, reason, advice);
    private static SafetyVerdict Caution(string reason, string? advice = null) => new(SafetyLevel.Caution, reason, advice);
}
