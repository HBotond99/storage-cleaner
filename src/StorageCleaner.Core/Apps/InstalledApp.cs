using Microsoft.Win32;

namespace StorageCleaner.Core.Apps;

public enum AppKind
{
    /// <summary>Windows Installer product: removed with <c>msiexec /x {ProductCode}</c>.</summary>
    Msi,
    /// <summary>Other desktop app: removed by running its registered uninstaller.</summary>
    Win32,
    /// <summary>Store / MSIX package: removed by the package manager.</summary>
    Store,
}

public enum AppClass
{
    Application,
    /// <summary>A device driver package. Removing it can stop a device working.</summary>
    Driver,
    /// <summary>A runtime other apps may depend on (VC++ redistributable, .NET, WebView2, …).</summary>
    SharedRuntime,
    /// <summary>Part of Windows, an update, a framework package or a hidden sub-component: never uninstalled here.</summary>
    WindowsComponent,
}

public enum SizeSource
{
    Unknown,
    /// <summary>The install folder was measured on disk.</summary>
    Measured,
    /// <summary>The size the publisher wrote into the registry (often inaccurate).</summary>
    Reported,
}

/// <summary>Where a desktop app is registered, so the registration can be checked again after uninstalling.</summary>
public sealed record RegistryLocation(RegistryHive Hive, RegistryView View, string KeyPath)
{
    public override string ToString() =>
        $"{(Hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU")}{(View == RegistryView.Registry32 ? " (32-bit)" : "")}\\{KeyPath}";
}

/// <summary>An installed application as Windows registers it. Nothing here removes anything.</summary>
public sealed class InstalledApp
{
    public required string Id { get; init; }
    public required AppKind Kind { get; init; }
    public required AppClass Class { get; init; }
    public required string Name { get; init; }
    public string Publisher { get; init; } = "";
    public string Version { get; init; } = "";
    /// <summary>Normalized install folder, or null if the app doesn't register one.</summary>
    public string? InstallLocation { get; init; }
    public DateTime? InstallDate { get; init; }
    /// <summary>Publisher-reported size in bytes (registry EstimatedSize), if any.</summary>
    public long? ReportedSize { get; init; }
    /// <summary>Measured size of the install folder on disk, once measured.</summary>
    public long? MeasuredSize { get; set; }
    /// <summary>Why the folder was not measured (e.g. shared or too broad a location), if applicable.</summary>
    public string? MeasureNote { get; set; }
    public bool IsPerUser { get; init; }

    // Icons
    public string? IconPath { get; init; }
    public int IconIndex { get; init; }

    // Desktop apps
    public RegistryLocation? Registry { get; init; }
    public string? UninstallCommand { get; init; }
    public Guid? ProductCode { get; init; }
    /// <summary>The registry entry says not to remove it from here (NoRemove=1).</summary>
    public bool NoRemove { get; init; }

    // Store apps
    public string? PackageFullName { get; init; }
    public string? PackageFamilyName { get; init; }

    public SizeSource SizeSource => MeasuredSize is not null ? SizeSource.Measured : ReportedSize is > 0 ? SizeSource.Reported : SizeSource.Unknown;
    public long Size => MeasuredSize ?? ReportedSize ?? 0;

    /// <summary>Null if the app can be uninstalled here; otherwise the reason it can't.</summary>
    public string? CannotUninstallReason => Class switch
    {
        AppClass.WindowsComponent => "Part of Windows or another product. It is not uninstalled on its own.",
        _ when NoRemove => "The publisher registered it as not removable from here.",
        _ when Kind == AppKind.Store && PackageFullName is null => "The package could not be identified.",
        _ when Kind == AppKind.Msi && ProductCode is null => "The Windows Installer product code is missing.",
        _ when Kind == AppKind.Win32 && string.IsNullOrWhiteSpace(UninstallCommand) => "It has no registered uninstaller.",
        _ => null,
    };

    public bool CanUninstall => CannotUninstallReason is null;

    /// <summary>A warning to acknowledge before uninstalling, if any.</summary>
    public string? Warning => Class switch
    {
        AppClass.SharedRuntime => "This is a shared runtime. Other apps may depend on it and stop working without it.",
        AppClass.Driver => "This is a device driver. A device that uses it may stop working until a driver is installed again.",
        _ => null,
    };

    /// <summary>How it will be removed, in words, for the confirmation dialog.</summary>
    public string MechanismDescription => Kind switch
    {
        AppKind.Msi => $"Windows Installer will remove it (msiexec /x {ProductCode:B}).",
        AppKind.Store => "Windows will remove the app package (the same as uninstalling it in Settings).",
        _ => $"Its own uninstaller will run: {UninstallCommand}",
    };

    public override string ToString() => $"{Name} ({Kind}, {Class})";
}
