using Windows.ApplicationModel;
using Windows.Management.Deployment;
using StorageCleaner.Core.Util;

namespace StorageCleaner.Core.Apps;

/// <summary>Reads Store / MSIX apps installed for the current user. Read-only.</summary>
public sealed class PackagedAppSource
{
    public List<InstalledApp> Load()
    {
        var apps = new List<InstalledApp>();
        var pm = new PackageManager();
        foreach (var p in pm.FindPackagesForUser(string.Empty))
        {
            try
            {
                if (p.IsResourcePackage) continue; // language/scale add-ons of another package
                var app = FromPackage(p);
                if (app is not null) apps.Add(app);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or ArgumentException)
            {
                // A broken package registration is skipped.
            }
        }
        return apps;
    }

    private static InstalledApp? FromPackage(Package p)
    {
        string fullName = p.Id.FullName;
        string name = Safe(() => p.DisplayName);
        if (string.IsNullOrWhiteSpace(name) || name.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)) name = p.Id.Name;
        string? location = Safe(() => p.InstalledPath);
        var v = p.Id.Version;

        var cls = p.SignatureKind == PackageSignatureKind.System || p.IsFramework ? AppClass.WindowsComponent : AppClass.Application;
        return new InstalledApp
        {
            Id = $"msix:{fullName}",
            Kind = AppKind.Store,
            Class = cls,
            Name = name,
            Publisher = Safe(() => p.PublisherDisplayName) is { Length: > 0 } pub ? pub : p.Id.Publisher,
            Version = $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}",
            InstallLocation = string.IsNullOrEmpty(location) ? null : PathUtil.Normalize(location),
            InstallDate = Safe(() => (DateTime?)p.InstalledDate.LocalDateTime),
            IsPerUser = true,
            PackageFullName = fullName,
            PackageFamilyName = p.Id.FamilyName,
        };
    }

    /// <summary>True if the package is still installed for the current user.</summary>
    public static bool IsStillRegistered(InstalledApp app) =>
        app.PackageFullName is { } n && new PackageManager().FindPackageForUser(string.Empty, n) is not null;

    private static T Safe<T>(Func<T> f)
    {
        try { return f(); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return default!;
        }
    }
}
