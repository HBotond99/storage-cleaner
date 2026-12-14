using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using StorageCleaner.Core.Util;

namespace StorageCleaner.Core.Apps;

/// <summary>A registry key whose subkeys are uninstall entries.</summary>
public sealed record UninstallRoot(RegistryHive Hive, RegistryView View, string Path);

/// <summary>Reads desktop (Win32 and MSI) apps from the registry's Uninstall keys. Read-only.</summary>
public sealed partial class Win32AppSource
{
    public const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    public static readonly IReadOnlyList<UninstallRoot> DefaultRoots =
    [
        new(RegistryHive.LocalMachine, RegistryView.Registry64, UninstallPath),
        new(RegistryHive.LocalMachine, RegistryView.Registry32, UninstallPath), // WOW6432Node
        new(RegistryHive.CurrentUser, RegistryView.Registry64, UninstallPath),
    ];

    private readonly IReadOnlyList<UninstallRoot> _roots;

    public Win32AppSource(IReadOnlyList<UninstallRoot>? roots = null) => _roots = roots ?? DefaultRoots;

    public List<InstalledApp> Load()
    {
        var apps = new List<InstalledApp>();
        foreach (var root in _roots)
        {
            using var hive = RegistryKey.OpenBaseKey(root.Hive, root.View);
            using var key = hive.OpenSubKey(root.Path);
            if (key is null) continue;
            foreach (var name in key.GetSubKeyNames())
            {
                try
                {
                    using var sub = key.OpenSubKey(name);
                    if (sub is null) continue;
                    var app = Parse(name, sub.GetValue, root);
                    if (app is not null) apps.Add(app);
                }
                catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
                {
                    // An unreadable entry is skipped; it can't be uninstalled from here either.
                }
            }
        }
        return apps;
    }

    /// <summary>True if the app's uninstall entry still exists.</summary>
    public static bool IsStillRegistered(InstalledApp app)
    {
        if (app.Registry is not { } r) return false;
        using var hive = RegistryKey.OpenBaseKey(r.Hive, r.View);
        using var key = hive.OpenSubKey(r.KeyPath);
        return key is not null;
    }

    [GeneratedRegex(@"\bKB\d{6,}\b", RegexOptions.IgnoreCase)]
    private static partial Regex HotfixName();

    [GeneratedRegex(@"Visual C\+\+ .*(Redistributable|Runtime)|Microsoft \.NET|\.NET (Runtime|Desktop Runtime)|Windows Desktop Runtime|ASP\.NET Core .*(Runtime|Hosting)|WebView2 Runtime|Windows App (SDK )?Runtime|DirectX|Java\(TM\)|Java .*Runtime|\bJRE\b|Visual Studio Tools for Office Runtime|Microsoft Access database engine|Universal C Runtime",
        RegexOptions.IgnoreCase)]
    private static partial Regex RuntimeName();

    private static readonly string[] UpdateReleaseTypes = ["Update", "Hotfix", "Security Update", "Service Pack", "Update Rollup"];

    /// <summary>Builds an app from one uninstall entry's values, or null if it isn't a listable app (no display name).</summary>
    internal static InstalledApp? Parse(string keyName, Func<string, object?> value, UninstallRoot root)
    {
        string? S(string n) => value(n) is { } v ? Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim() : null;
        int? I(string n) => value(n) switch { int i => i, long l => (int)l, string s when int.TryParse(s, out var x) => x, _ => null };

        string? name = S("DisplayName");
        if (string.IsNullOrWhiteSpace(name)) return null;

        string? uninstall = Expand(S("UninstallString"));
        bool msi = I("WindowsInstaller") == 1;
        Guid? productCode = msi && Guid.TryParse(keyName, out var g) ? g : null;

        var cls = AppClass.Application;
        string? releaseType = S("ReleaseType");
        if (I("SystemComponent") == 1 || !string.IsNullOrEmpty(S("ParentKeyName"))
            || (releaseType is not null && UpdateReleaseTypes.Contains(releaseType, StringComparer.OrdinalIgnoreCase))
            || HotfixName().IsMatch(name))
            cls = AppClass.WindowsComponent;
        else if (uninstall is not null && (uninstall.Contains(@"\DIFX\", StringComparison.OrdinalIgnoreCase)
                                          || uninstall.Contains("dpinst", StringComparison.OrdinalIgnoreCase)))
            cls = AppClass.Driver;
        else if (RuntimeName().IsMatch(name))
            cls = AppClass.SharedRuntime;

        var (iconPath, iconIndex) = ParseIcon(S("DisplayIcon"));
        int? kb = I("EstimatedSize");

        return new InstalledApp
        {
            Id = $"win32:{root.Hive}:{root.View}:{keyName}",
            Kind = productCode is not null ? AppKind.Msi : AppKind.Win32,
            Class = cls,
            Name = name,
            Publisher = S("Publisher") ?? "",
            Version = S("DisplayVersion") ?? "",
            InstallLocation = NormalizeLocation(S("InstallLocation")),
            InstallDate = ParseDate(S("InstallDate")),
            ReportedSize = kb is > 0 ? kb.Value * 1024L : null,
            IsPerUser = root.Hive == RegistryHive.CurrentUser,
            IconPath = iconPath,
            IconIndex = iconIndex,
            Registry = new RegistryLocation(root.Hive, root.View, $@"{root.Path}\{keyName}"),
            UninstallCommand = uninstall,
            ProductCode = productCode,
            NoRemove = I("NoRemove") == 1,
        };
    }

    private static string? Expand(string? s) => string.IsNullOrWhiteSpace(s) ? null : Environment.ExpandEnvironmentVariables(s.Trim());

    internal static string? NormalizeLocation(string? raw)
    {
        var s = Expand(raw)?.Trim('"', ' ');
        if (string.IsNullOrEmpty(s)) return null;
        try { return Path.IsPathFullyQualified(s) ? PathUtil.Normalize(s) : null; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    /// <summary>"C:\x\app.exe,0" or "\"C:\x\app.exe\"" → (path, index).</summary>
    internal static (string? Path, int Index) ParseIcon(string? raw)
    {
        var s = Expand(raw);
        if (s is null) return (null, 0);
        int index = 0;
        int comma = s.LastIndexOf(',');
        if (comma > 0 && int.TryParse(s[(comma + 1)..].Trim(), out var i))
        {
            index = i;
            s = s[..comma];
        }
        s = s.Trim().Trim('"');
        return (s.Length > 0 ? s : null, index);
    }

    private static DateTime? ParseDate(string? s) =>
        s is { Length: 8 } && DateTime.TryParseExact(s, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    /// <summary>
    /// Splits a registered uninstall command into the program and its arguments. Handles quoted paths, unquoted paths
    /// with spaces (by finding the longest prefix that is an existing file), and bare program names (msiexec.exe).
    /// </summary>
    public static (string FileName, string Arguments)? SplitCommand(string command, Func<string, bool>? fileExists = null)
    {
        fileExists ??= File.Exists;
        var c = command.Trim();
        if (c.Length == 0) return null;
        if (c[0] == '"')
        {
            int end = c.IndexOf('"', 1);
            if (end < 0) return (c.Trim('"'), "");
            return (c[1..end], c[(end + 1)..].Trim());
        }
        // Unquoted: try every space as the end of the program path, longest existing file first.
        var spaces = new List<int>();
        for (int i = 0; i < c.Length; i++) if (c[i] == ' ') spaces.Add(i);
        foreach (int sp in Enumerable.Reverse(spaces))
        {
            var candidate = c[..sp];
            if (Path.IsPathFullyQualified(candidate) && fileExists(candidate)) return (candidate, c[(sp + 1)..].Trim());
        }
        if (Path.IsPathFullyQualified(c) && fileExists(c)) return (c, "");
        int first = c.IndexOf(' ');
        return first < 0 ? (c, "") : (c[..first], c[(first + 1)..].Trim());
    }
}
