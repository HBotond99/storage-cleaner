namespace StorageCleaner.Core.Platform;

public sealed record DriveSnapshot(
    string RootPath,
    string Label,
    string FileSystem,
    DriveType Type,
    long TotalBytes,
    long FreeBytes)
{
    public long UsedBytes => TotalBytes - FreeBytes;
    public double UsedFraction => TotalBytes > 0 ? (double)UsedBytes / TotalBytes : 0;
    public string Letter => RootPath.TrimEnd('\\');

    /// <summary>
    /// Name of the cloud service if this drive is a cloud-sync virtual drive (e.g. Google Drive for desktop).
    /// Its contents live online, so scanning it lists cloud files rather than local disk usage.
    /// </summary>
    public string? CloudProvider => DriveService.DetectCloudProvider(Label);
}

public static class DriveService
{
    private static readonly string[] CloudLabels = ["Google Drive", "OneDrive", "Dropbox", "Box", "pCloud Drive", "MEGA", "iCloud Drive"];

    public static string? DetectCloudProvider(string? volumeLabel)
        => string.IsNullOrWhiteSpace(volumeLabel)
            ? null
            : CloudLabels.FirstOrDefault(c => volumeLabel.StartsWith(c, StringComparison.OrdinalIgnoreCase));

    /// <summary>Ready fixed and removable drives. Network and optical drives are excluded.</summary>
    public static IReadOnlyList<DriveSnapshot> GetDrives()
    {
        var list = new List<DriveSnapshot>();
        foreach (var d in DriveInfo.GetDrives())
        {
            if (d.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
            try
            {
                if (!d.IsReady) continue;
                list.Add(new DriveSnapshot(d.RootDirectory.FullName, d.VolumeLabel, d.DriveFormat, d.DriveType,
                    d.TotalSize, d.TotalFreeSpace));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Drive became unavailable between enumeration and query; skip it.
            }
        }
        return list;
    }

    public static DriveSnapshot? TryGet(string path)
    {
        var root = Path.GetPathRoot(path);
        return root is null
            ? null
            : GetDrives().FirstOrDefault(d => string.Equals(d.RootPath, root, StringComparison.OrdinalIgnoreCase));
    }
}
