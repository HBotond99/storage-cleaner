using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace StorageCleaner.Setup;

public sealed record InstallOptions
{
    public required string InstallDir { get; init; }
    public bool DesktopShortcut { get; init; }
    public string StartMenuDir { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
    public string DesktopDir { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    /// <summary>Under HKEY_CURRENT_USER.</summary>
    public string UninstallKey { get; init; } = Installer.DefaultUninstallKey;
}

public sealed record InstalledInfo(string Version, string InstallDir);

/// <summary>
/// Per-user install of Storage Cleaner: files in %LOCALAPPDATA%\Programs\Storage Cleaner, a Start Menu shortcut,
/// and an entry in Windows' installed-apps list (HKCU Uninstall key). No administrator rights are needed.
/// </summary>
public static class Installer
{
    public const string AppName = "Storage Cleaner";
    public const string Publisher = "Storage Cleaner";
    public const string AppExe = "StorageCleaner.exe";
    public const string UninstallerExe = "Uninstall.exe";
    /// <summary>Written into the install folder; the uninstaller only ever deletes a folder that carries it.</summary>
    public const string MarkerFile = ".storagecleaner-install";
    public const string DefaultUninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\StorageCleaner";
    public static string ShortcutName => AppName + ".lnk";

    public static string Version =>
        typeof(Installer).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "1.0.0";

    public static string DefaultInstallDir =>
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", AppName);

    public static string UserDataDir =>
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StorageCleaner");

    public static Stream? OpenPayload() => typeof(Installer).Assembly.GetManifestResourceStream("payload.zip");

    public static Icon? AppIcon()
    {
        using var s = typeof(Installer).Assembly.GetManifestResourceStream("StorageCleaner.ico");
        return s is null ? null : new Icon(s);
    }

    public static InstalledInfo? FindInstalled(string key = DefaultUninstallKey)
    {
        using var k = Registry.CurrentUser.OpenSubKey(key);
        if (k?.GetValue("InstallLocation") is not string dir || string.IsNullOrWhiteSpace(dir)) return null;
        return new InstalledInfo(k.GetValue("DisplayVersion") as string ?? "?", dir);
    }

    /// <summary>Storage Cleaner processes running from <paramref name="dir"/>.</summary>
    public static List<Process> RunningFrom(string dir)
    {
        var list = new List<Process>();
        string full = Path.GetFullPath(dir).TrimEnd('\\') + "\\";
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(AppExe)))
        {
            try
            {
                if (p.MainModule?.FileName is { } f && f.StartsWith(full, StringComparison.OrdinalIgnoreCase)) list.Add(p);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        }
        return list;
    }

    private static bool IsOurs(string dir) => File.Exists(Path.Join(dir, MarkerFile));

    private static bool IsEmptyDir(string dir) => !Directory.EnumerateFileSystemEntries(dir).Any();

    // ---- Install ------------------------------------------------------------------------------

    /// <summary>
    /// Installs (or updates) from the payload zip. Files are unpacked next to the target first and swapped in only when
    /// complete, so a failed update leaves the previous version working. <paramref name="uninstallerSource"/> is copied
    /// in as Uninstall.exe if the package has none.
    /// </summary>
    public static void Install(InstallOptions o, Stream payload, string uninstallerSource, IProgress<(double Fraction, string Text)>? progress = null)
    {
        string dir = Path.GetFullPath(o.InstallDir).TrimEnd('\\');
        if (Path.GetPathRoot(dir)!.TrimEnd('\\').Equals(dir, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose a folder, not the root of a drive.");
        // Accept the folder if it carries our marker, is empty, or is where Windows says Storage Cleaner is installed
        // (e.g. a previous uninstall that could not finish).
        bool registered = FindInstalled(o.UninstallKey) is { } prev
                          && Path.GetFullPath(prev.InstallDir).TrimEnd('\\').Equals(dir, StringComparison.OrdinalIgnoreCase);
        if (Directory.Exists(dir) && !IsOurs(dir) && !IsEmptyDir(dir) && !registered)
            throw new InvalidOperationException($"The folder {dir} already exists and was not created by this setup. Choose another folder or empty it first.");

        string staging = dir + ".new";
        string old = dir + ".old";
        foreach (var leftover in new[] { staging, old })
            if (Directory.Exists(leftover))
            {
                if (!IsOurs(leftover)) throw new InvalidOperationException($"{leftover} exists and was not created by this setup. Remove it first.");
                Directory.Delete(leftover, recursive: true);
            }

        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Join(staging, MarkerFile), $"Installed by Storage Cleaner Setup {Version}. The uninstaller removes this folder.\r\n");
        using (var zip = new ZipArchive(payload, ZipArchiveMode.Read, leaveOpen: true))
        {
            long total = Math.Max(1, zip.Entries.Sum(e => e.Length));
            long done = 0;
            string root = Path.GetFullPath(staging) + "\\";
            foreach (var entry in zip.Entries)
            {
                string target = Path.GetFullPath(Path.Join(staging, entry.FullName));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"The installer package contains an invalid path: {entry.FullName}");
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) { Directory.CreateDirectory(target); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, overwrite: true);
                done += entry.Length;
                progress?.Report((0.9 * done / total, $"Copying {entry.FullName}"));
            }
        }
        if (!File.Exists(Path.Join(staging, AppExe)))
            throw new InvalidDataException($"The installer package does not contain {AppExe}.");
        // The build puts a payload-free copy of this program in the package as Uninstall.exe; fall back to this exe.
        string uninstaller = Path.Join(staging, UninstallerExe);
        if (!File.Exists(uninstaller)) File.Copy(uninstallerSource, uninstaller);

        progress?.Report((0.92, "Replacing the previous version"));
        if (Directory.Exists(dir)) Directory.Move(dir, old);
        Directory.Move(staging, dir);
        if (Directory.Exists(old))
        {
            try { Directory.Delete(old, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // ours and harmless; removed on the next update
        }

        progress?.Report((0.95, "Creating shortcuts"));
        string exe = Path.Join(dir, AppExe);
        Directory.CreateDirectory(o.StartMenuDir);
        Shortcut.Create(Path.Join(o.StartMenuDir, ShortcutName), exe, dir, "Find what uses your disk space and clean it up safely");
        string desktopLink = Path.Join(o.DesktopDir, ShortcutName);
        if (o.DesktopShortcut) Shortcut.Create(desktopLink, exe, dir, "Storage Cleaner");
        else if (File.Exists(desktopLink) && Shortcut.PointsInto(desktopLink, dir)) File.Delete(desktopLink); // unticked on update

        long bytes = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
        using (var k = Registry.CurrentUser.CreateSubKey(o.UninstallKey))
        {
            k.SetValue("DisplayName", AppName);
            k.SetValue("DisplayVersion", Version);
            k.SetValue("Publisher", Publisher);
            k.SetValue("DisplayIcon", $"{exe},0");
            k.SetValue("InstallLocation", dir);
            k.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
            k.SetValue("UninstallString", $"\"{Path.Join(dir, UninstallerExe)}\" /uninstall");
            k.SetValue("QuietUninstallString", $"\"{Path.Join(dir, UninstallerExe)}\" /uninstall /quiet");
            k.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, bytes / 1024), RegistryValueKind.DWord);
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
        progress?.Report((1.0, "Done"));
    }

    // ---- Uninstall ----------------------------------------------------------------------------

    /// <summary>
    /// Removes the program folder (only if it carries the setup's marker), its shortcuts and its registry entry, and
    /// optionally Storage Cleaner's own data. Returns every problem; nothing is skipped silently.
    /// </summary>
    public static List<string> Uninstall(InstallOptions o, bool removeUserData)
    {
        var problems = new List<string>();
        string dir = Path.GetFullPath(o.InstallDir).TrimEnd('\\');

        foreach (var link in new[] { Path.Join(o.StartMenuDir, ShortcutName), Path.Join(o.DesktopDir, ShortcutName) })
        {
            try
            {
                if (!File.Exists(link)) continue;
                if (Shortcut.PointsInto(link, dir)) File.Delete(link);
                else problems.Add($"The shortcut {link} was left because it does not point into {dir}.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { problems.Add($"Shortcut {link}: {ex.Message}"); }
        }

        if (!Directory.Exists(dir)) { }
        else if (!IsOurs(dir))
            problems.Add($"{dir} was not removed because it does not carry this setup's marker file, so it may not be Storage Cleaner's folder.");
        else
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problems.Add($"{dir} could not be removed completely: {ex.Message}");
            }
        }

        if (removeUserData && Directory.Exists(UserDataDir))
        {
            try { Directory.Delete(UserDataDir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { problems.Add($"{UserDataDir}: {ex.Message}"); }
        }

        if (!Directory.Exists(dir)) Registry.CurrentUser.DeleteSubKeyTree(o.UninstallKey, throwOnMissingSubKey: false);
        else problems.Add("The entry in Windows' installed-apps list was kept because files are left; run the uninstaller again to finish.");
        return problems;
    }
}

/// <summary>Creates and reads .lnk files through the shell's own IShellLink (no scripting host).</summary>
internal static class Shortcut
{
    public static void Create(string linkPath, string target, string workingDir, string description)
    {
        var link = (IShellLinkW)new ShellLink();
        link.SetPath(target);
        link.SetWorkingDirectory(workingDir);
        link.SetDescription(description);
        link.SetIconLocation(target, 0);
        ((IPersistFile)link).Save(linkPath, true);
        Marshal.ReleaseComObject(link);
        if (!File.Exists(linkPath)) throw new IOException($"The shortcut {linkPath} could not be created.");
    }

    public static bool PointsInto(string linkPath, string dir)
    {
        var link = (IShellLinkW)new ShellLink();
        try
        {
            ((IPersistFile)link).Load(linkPath, 0);
            var sb = new System.Text.StringBuilder(1024);
            link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
            string target = sb.ToString();
            return target.StartsWith(dir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }
        catch (COMException) { return false; }
        finally { Marshal.ReleaseComObject(link); }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

    // Declared here rather than using System.Runtime.InteropServices.ComTypes.IPersistFile: the trimmed setup build
    // strips the framework's copy, after which saving silently did nothing.
    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, int dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string? pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszFile, int cch, IntPtr pfd, int fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }
}
