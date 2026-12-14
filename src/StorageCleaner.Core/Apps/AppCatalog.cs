using StorageCleaner.Core.Safety;
using StorageCleaner.Core.Scanning;
using StorageCleaner.Core.Util;

namespace StorageCleaner.Core.Apps;

/// <summary>All installed apps (desktop and Store), with install-folder sizes measured where that is meaningful.</summary>
public sealed class AppCatalog
{
    private readonly Win32AppSource _win32;
    private readonly PackagedAppSource? _store;
    private readonly SafetyPolicy _policy;

    public AppCatalog(SafetyPolicy policy, Win32AppSource? win32 = null, PackagedAppSource? store = null, bool includeStore = true)
    {
        _policy = policy;
        _win32 = win32 ?? new Win32AppSource();
        _store = includeStore ? store ?? new PackagedAppSource() : null;
    }

    /// <summary>Lists apps (registry and package manager only; nothing is measured yet). Store errors are reported, not thrown.</summary>
    public (List<InstalledApp> Apps, string? StoreError) Load()
    {
        var apps = _win32.Load();
        string? storeError = null;
        if (_store is not null)
        {
            try { apps.AddRange(_store.Load()); }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or InvalidOperationException)
            {
                storeError = $"Store apps could not be listed: {ex.Message}";
            }
        }
        return (apps, storeError);
    }

    /// <summary>
    /// A folder is only measured if it belongs to the app alone: not a drive root, not a standard folder such as
    /// Program Files, Windows, ProgramData, AppData or the user profile, and not a parent of another app's folder.
    /// </summary>
    public bool IsMeasurableLocation(string location)
    {
        var loc = _policy.Locations;
        if (PathUtil.IsVolumeRoot(location)) return false;
        string[] broad =
        [
            loc.WindowsDir, loc.ProgramFiles, loc.ProgramFilesX86, loc.ProgramData, loc.UsersRoot, loc.UserProfile,
            loc.AppDataLocal, loc.AppDataRoaming, Path.Join(loc.UserProfile, "AppData"), loc.UserTemp,
            Path.Join(loc.AppDataLocal, "Programs"), Path.Join(loc.ProgramFiles, "WindowsApps"),
            Path.Join(loc.ProgramFiles, "Common Files"), Path.Join(loc.ProgramFilesX86, "Common Files"),
        ];
        if (broad.Any(b => string.Equals(b, location, StringComparison.OrdinalIgnoreCase))) return false;
        if (loc.UserShellFolders.Any(s => PathUtil.IsSameOrUnder(s, location))) return false;
        return !PathUtil.IsSameOrUnder(loc.WindowsDir, location) && !PathUtil.IsStrictlyUnder(location, loc.WindowsDir);
    }

    /// <summary>
    /// Measures install folders. Uses the scan tree when it covers the folder (no disk access), otherwise reads the
    /// folder. Folders shared by several apps, or containing another app's folder, are measured but noted.
    /// </summary>
    public void Measure(IReadOnlyList<InstalledApp> apps, FsNode? scanRoot, Action<InstalledApp>? measured = null, CancellationToken ct = default)
    {
        var withLocation = apps.Where(a => a.InstallLocation is not null && a.Class != AppClass.WindowsComponent).ToList();
        var sharing = withLocation.GroupBy(a => a.InstallLocation!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var allLocations = sharing.Keys.ToList();

        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct };
        try
        {
            Parallel.ForEach(withLocation, options, app =>
            {
                var location = app.InstallLocation!;
                if (!IsMeasurableLocation(location))
                {
                    app.MeasureNote = "Its registered folder is a shared location, so it was not measured.";
                    measured?.Invoke(app);
                    return;
                }
                long? size = null;
                if (scanRoot is not null && PathUtil.IsSameOrUnder(location, scanRoot.FullPath)
                    && TreeEditor.FindByPath(scanRoot, location) is { IsDirectory: true } node
                    && !node.Has(NodeFlags.AccessDenied) && !node.Has(NodeFlags.Incomplete))
                {
                    size = node.SizeOnDisk;
                }
                else if (Directory.Exists(PathUtil.ToExtended(location)))
                {
                    var r = Scanner.Scan(location, cancellationToken: ct);
                    if (!r.Root.Has(NodeFlags.AccessDenied)) size = r.Root.SizeOnDisk;
                }
                app.MeasuredSize = size;
                if (sharing[location] > 1) app.MeasureNote = $"Its folder is shared with {sharing[location] - 1} other registered app(s).";
                else if (allLocations.Any(o => PathUtil.IsStrictlyUnder(o, location)))
                    app.MeasureNote = "Its folder contains another app's folder; that app is counted here too.";
                else if (size is null) app.MeasureNote = "Its folder could not be read.";
                measured?.Invoke(app);
            });
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Folders of installed apps, for the safety policy's "inside an installed application" caution.</summary>
    public IEnumerable<string> ApplicationRoots(IEnumerable<InstalledApp> apps) => apps
        .Where(a => a.InstallLocation is not null && a.Class != AppClass.WindowsComponent && IsMeasurableLocation(a.InstallLocation))
        .Select(a => a.InstallLocation!);

    public static bool IsStillInstalled(InstalledApp app) =>
        app.Kind == AppKind.Store ? PackagedAppSource.IsStillRegistered(app) : Win32AppSource.IsStillRegistered(app);
}
