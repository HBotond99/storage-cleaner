using System.Diagnostics;
using Microsoft.Win32;
using StorageCleaner.Core.Apps;
using StorageCleaner.Core.Safety;

namespace StorageCleaner.Tests;

public sealed class AppTests : IDisposable
{
    private readonly Sandbox _sb = new();
    private readonly SafetyPolicy _policy = SafetyPolicy.CreateDefault();
    // A private registry area shaped like an Uninstall key, so test entries never show up in Windows' app list.
    private readonly string _regBase = $@"Software\StorageCleanerTests\{Guid.NewGuid():N}";
    private UninstallRoot Root => new(RegistryHive.CurrentUser, RegistryView.Registry64, _regBase + @"\Uninstall");
    private static CancellationToken CT => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_regBase, throwOnMissingSubKey: false);
        using (var parent = Registry.CurrentUser.OpenSubKey(@"Software\StorageCleanerTests", writable: true))
            if (parent is { SubKeyCount: 0 }) Registry.CurrentUser.DeleteSubKey(@"Software\StorageCleanerTests", false);
        _sb.Dispose();
    }

    private static InstalledApp? Parse(string key, Dictionary<string, object> values) =>
        Win32AppSource.Parse(key, n => values.GetValueOrDefault(n), new UninstallRoot(RegistryHive.LocalMachine, RegistryView.Registry64, Win32AppSource.UninstallPath));

    // ---- Registry parsing and classification ----------------------------------------------------

    [Fact]
    public void Parses_an_msi_product()
    {
        var app = Parse("{11111111-2222-3333-4444-555555555555}", new()
        {
            ["DisplayName"] = "Contoso Editor", ["Publisher"] = "Contoso", ["DisplayVersion"] = "2.1",
            ["WindowsInstaller"] = 1, ["EstimatedSize"] = 2048, ["InstallLocation"] = "\"C:\\Program Files\\Contoso\\\"",
            ["DisplayIcon"] = "\"C:\\Program Files\\Contoso\\editor.exe\",2", ["InstallDate"] = "20240315",
            ["UninstallString"] = "MsiExec.exe /X{11111111-2222-3333-4444-555555555555}",
        })!;
        Assert.Equal(AppKind.Msi, app.Kind);
        Assert.Equal(AppClass.Application, app.Class);
        Assert.Equal(Guid.Parse("11111111-2222-3333-4444-555555555555"), app.ProductCode);
        Assert.Equal(2048 * 1024L, app.ReportedSize);
        Assert.Equal(SizeSource.Reported, app.SizeSource);
        Assert.Equal(@"C:\Program Files\Contoso", app.InstallLocation);
        Assert.Equal(@"C:\Program Files\Contoso\editor.exe", app.IconPath);
        Assert.Equal(2, app.IconIndex);
        Assert.Equal(new DateTime(2024, 3, 15), app.InstallDate);
        Assert.True(app.CanUninstall);
        Assert.Contains("msiexec /x {11111111-2222-3333-4444-555555555555}", app.MechanismDescription);
    }

    [Theory]
    [InlineData("Plain App", null, null, AppClass.Application)]
    [InlineData("Some Helper", "SystemComponent", 1, AppClass.WindowsComponent)]
    [InlineData("Security Update for Foo (KB1234567)", null, null, AppClass.WindowsComponent)]
    [InlineData("Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.40", null, null, AppClass.SharedRuntime)]
    [InlineData("Microsoft Edge WebView2 Runtime", null, null, AppClass.SharedRuntime)]
    [InlineData("Microsoft Windows Desktop Runtime - 8.0.11 (x64)", null, null, AppClass.SharedRuntime)]
    public void Classifies_entries(string name, string? extraKey, object? extraValue, AppClass expected)
    {
        var values = new Dictionary<string, object> { ["DisplayName"] = name, ["UninstallString"] = @"C:\x\uninst.exe" };
        if (extraKey is not null) values[extraKey] = extraValue!;
        Assert.Equal(expected, Parse("k", values)!.Class);
    }

    [Fact]
    public void Updates_drivers_and_hidden_entries_are_classified_and_protected()
    {
        var update = Parse("u", new() { ["DisplayName"] = "Hotfix", ["ParentKeyName"] = "Office", ["UninstallString"] = "x" })!;
        Assert.Equal(AppClass.WindowsComponent, update.Class);
        Assert.False(update.CanUninstall);

        // Driver packages have localised names; they are recognised by their uninstaller.
        var driver = Parse("d", new()
        {
            ["DisplayName"] = "Windows illesztőprogram-csomag - Holybro (usbser) Ports",
            ["UninstallString"] = @"C:\PROGRA~1\DIFX\8730326CFC0D32D8\DPInstx64.exe /d /u C:\WINDOWS\System32\DriverStore\x.inf",
        })!;
        Assert.Equal(AppClass.Driver, driver.Class);
        Assert.True(driver.CanUninstall);
        Assert.Contains("device driver", driver.Warning);

        var noRemove = Parse("n", new() { ["DisplayName"] = "Locked", ["UninstallString"] = "x", ["NoRemove"] = 1 })!;
        Assert.False(noRemove.CanUninstall);

        var noUninstaller = Parse("q", new() { ["DisplayName"] = "Orphan" })!;
        Assert.Equal("It has no registered uninstaller.", noUninstaller.CannotUninstallReason);

        Assert.Null(Parse("empty", new() { ["UninstallString"] = "x" })); // no display name: not an app
    }

    [Fact]
    public void Msi_flag_without_a_product_code_key_uses_the_uninstall_string()
    {
        var app = Parse("SomeVendorKey", new() { ["DisplayName"] = "Bundle", ["WindowsInstaller"] = 1, ["UninstallString"] = @"""C:\x\setup.exe"" /uninstall" })!;
        Assert.Equal(AppKind.Win32, app.Kind);
        Assert.True(app.CanUninstall);
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\App\\uninst.exe\" /allusers", "C:\\Program Files\\App\\uninst.exe", "/allusers")]
    [InlineData("C:\\Program Files\\App\\uninst.exe /x /y", "C:\\Program Files\\App\\uninst.exe", "/x /y")]
    [InlineData("C:\\Program Files\\App\\uninst.exe", "C:\\Program Files\\App\\uninst.exe", "")]
    [InlineData("MsiExec.exe /X{1234}", "MsiExec.exe", "/X{1234}")]
    [InlineData("\"C:\\a b\\u.exe\"", "C:\\a b\\u.exe", "")]
    public void Splits_uninstall_commands(string command, string file, string args)
    {
        var r = Win32AppSource.SplitCommand(command, p => p == @"C:\Program Files\App\uninst.exe")!.Value;
        Assert.Equal(file, r.FileName);
        Assert.Equal(args, r.Arguments);
    }

    [Fact]
    public void Lists_and_rechecks_registry_entries()
    {
        using (var k = Registry.CurrentUser.CreateSubKey(Root.Path + @"\TestApp"))
        {
            k.SetValue("DisplayName", "Test App");
            k.SetValue("UninstallString", @"C:\nowhere\u.exe");
        }
        using (Registry.CurrentUser.CreateSubKey(Root.Path + @"\NoName")) { }

        var apps = new Win32AppSource([Root]).Load();
        var app = Assert.Single(apps);
        Assert.Equal("Test App", app.Name);
        Assert.True(app.IsPerUser);
        Assert.True(Win32AppSource.IsStillRegistered(app));

        Registry.CurrentUser.DeleteSubKeyTree(Root.Path + @"\TestApp");
        Assert.False(Win32AppSource.IsStillRegistered(app));
    }

    [Fact]
    public void Lists_store_packages_without_failing()
    {
        var apps = new PackagedAppSource().Load();
        Assert.All(apps, a =>
        {
            Assert.Equal(AppKind.Store, a.Kind);
            Assert.False(string.IsNullOrEmpty(a.PackageFullName));
            Assert.False(string.IsNullOrEmpty(a.Name));
        });
    }

    // ---- Sizes and safety ---------------------------------------------------------------------

    [Fact]
    public void Only_app_specific_folders_are_measured()
    {
        var catalog = new AppCatalog(_policy, includeStore: false);
        var loc = _policy.Locations;
        Assert.False(catalog.IsMeasurableLocation(loc.ProgramFiles));
        Assert.False(catalog.IsMeasurableLocation(@"C:\"));
        Assert.False(catalog.IsMeasurableLocation(loc.UserProfile));
        Assert.False(catalog.IsMeasurableLocation(loc.AppDataLocal));
        Assert.False(catalog.IsMeasurableLocation(loc.WindowsDir + @"\System32"));
        Assert.True(catalog.IsMeasurableLocation(Path.Join(loc.ProgramFiles, "Contoso")));
        Assert.True(catalog.IsMeasurableLocation(_sb.Root));
    }

    [Fact]
    public void Measures_install_folders_and_notes_shared_ones()
    {
        _sb.File(300_000, "A", "a.bin");
        _sb.File(100_000, "B", "b.bin");
        InstalledApp App(string id, string dir) => new()
        {
            Id = id, Kind = AppKind.Win32, Class = AppClass.Application, Name = id, InstallLocation = _sb.P(dir),
            UninstallCommand = "x", ReportedSize = 5,
        };
        var a = App("a", "A");
        var b1 = App("b1", "B");
        var b2 = App("b2", "B");
        new AppCatalog(_policy, includeStore: false).Measure([a, b1, b2], scanRoot: null, ct: CT);

        Assert.Equal(SizeSource.Measured, a.SizeSource);
        Assert.True(a.MeasuredSize >= 300_000);
        Assert.Null(a.MeasureNote);
        Assert.Contains("shared with 1 other", b1.MeasureNote);
        Assert.Equal(b1.MeasuredSize, b2.MeasuredSize);
    }

    [Fact]
    public void Registered_app_folders_get_a_caution_until_the_list_changes()
    {
        const string root = @"C:\SC_NoSuchVendor\App";
        Assert.Equal(SafetyLevel.Normal, _policy.Evaluate(root + @"\data.bin", false).Level);
        _policy.SetApplicationRoots([root]);
        var v = _policy.Evaluate(root + @"\data.bin", false);
        Assert.Equal(SafetyLevel.Caution, v.Level);
        Assert.Contains("Apps page", v.Advice);
        Assert.True(_policy.IsApplicationOrSystemArea(root + @"\data.bin"));
        _policy.SetApplicationRoots([]);
        Assert.Equal(SafetyLevel.Normal, _policy.Evaluate(root + @"\data.bin", false).Level);
    }

    // ---- Uninstalling (real processes, throwaway registrations) --------------------------------

    private UninstallService Service(TimeSpan? timeout = null) => new()
    {
        WindowStyle = ProcessWindowStyle.Hidden,
        SettleTime = TimeSpan.FromSeconds(1),
        Timeout = timeout ?? TimeSpan.FromMinutes(1),
    };

    /// <summary>Registers a fake app whose uninstaller is a batch file with the given body.</summary>
    private InstalledApp Register(string name, string scriptBody, AppClass cls = AppClass.Application)
    {
        string keyPath = $@"{Root.Path}\{name}";
        string folder = _sb.Dir("Apps", name);
        _sb.File(50_000, "Apps", name, "app.bin");
        string script = Path.Join(folder, "uninstall.cmd");
        string regKey = $@"HKCU\{keyPath}";
        File.WriteAllText(script, "@echo off\r\n" + scriptBody.Replace("{REG}", regKey).Replace("{DIR}", folder) + "\r\n");
        using (var k = Registry.CurrentUser.CreateSubKey(keyPath))
        {
            k.SetValue("DisplayName", name);
            k.SetValue("UninstallString", $"\"{script}\"");
            k.SetValue("InstallLocation", folder);
        }
        var app = new Win32AppSource([Root]).Load().Single(a => a.Name == name);
        return cls == AppClass.Application ? app : new InstalledApp
        {
            Id = app.Id, Kind = app.Kind, Class = cls, Name = app.Name, Registry = app.Registry,
            UninstallCommand = app.UninstallCommand, InstallLocation = app.InstallLocation,
        };
    }

    [Fact]
    public async Task Uninstall_is_verified_by_the_registration_disappearing()
    {
        // A well-behaved uninstaller: removes its files and its registration. (The script runs from inside the
        // folder, so it removes the folder's contents; the folder itself goes once the script has exited.)
        var app = Register("GoodApp", "reg delete \"{REG}\" /f >nul\r\ndel /q \"{DIR}\\app.bin\"");
        var r = await Service().UninstallAsync(app, stopWaiting: CT);
        Assert.Equal(UninstallOutcome.Uninstalled, r.Outcome);
        Assert.Contains("verified", r.Message);
        Assert.NotNull(r.Space);
        Assert.False(Win32AppSource.IsStillRegistered(app));
    }

    [Fact]
    public async Task Waits_for_an_uninstaller_that_hands_off_to_another_process()
    {
        // The registered uninstaller starts a helper and exits at once; the helper removes the app 3 s later.
        var app = Register("HandOffApp",
            "start \"\" /b powershell -NoProfile -WindowStyle Hidden -Command \"Start-Sleep 3; reg delete '{REG}' /f | Out-Null\"\r\nexit /b 0");
        var sw = Stopwatch.StartNew();
        var r = await Service().UninstallAsync(app, stopWaiting: CT);
        Assert.Equal(UninstallOutcome.Uninstalled, r.Outcome);
        Assert.True(sw.Elapsed >= TimeSpan.FromSeconds(2.5), $"returned after {sw.Elapsed}");
        Assert.Equal(app.InstallLocation, r.LeftoverFolder); // files were left behind and are reported, not deleted
    }

    [Fact]
    public async Task An_uninstaller_that_leaves_the_app_installed_is_not_reported_as_success()
    {
        var app = Register("StubbornApp", "exit /b 0");
        var r = await Service().UninstallAsync(app, stopWaiting: CT);
        Assert.Equal(UninstallOutcome.StillInstalled, r.Outcome);
        Assert.Contains("still installed", r.Message);
        Assert.Equal(0, r.BytesFreed);
        Assert.Null(r.LeftoverFolder);
        Assert.True(Win32AppSource.IsStillRegistered(app));
    }

    [Fact]
    public async Task Stopping_the_wait_never_claims_success()
    {
        var app = Register("SlowApp", "powershell -NoProfile -Command \"Start-Sleep 8\"");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(CT);
        cts.CancelAfter(TimeSpan.FromSeconds(1.5));
        var r = await Service().UninstallAsync(app, stopWaiting: cts.Token);
        Assert.Equal(UninstallOutcome.StoppedWaiting, r.Outcome);
        Assert.Equal(0, r.BytesFreed);
        Assert.True(Win32AppSource.IsStillRegistered(app));
    }

    [Fact]
    public async Task Nothing_runs_for_protected_or_already_removed_apps()
    {
        var component = Register("Component", "reg delete \"{REG}\" /f", AppClass.WindowsComponent);
        var r = await Service().UninstallAsync(component, stopWaiting: CT);
        Assert.Equal(UninstallOutcome.Failed, r.Outcome);
        Assert.True(Win32AppSource.IsStillRegistered(component)); // its uninstaller was not run

        var gone = Register("GoneApp", "exit /b 0");
        Registry.CurrentUser.DeleteSubKeyTree(gone.Registry!.KeyPath);
        r = await Service().UninstallAsync(gone, stopWaiting: CT);
        Assert.Equal(UninstallOutcome.NotInstalled, r.Outcome);
    }

    [Theory]
    [InlineData(0, true, false, UninstallOutcome.Uninstalled)]
    [InlineData(3010, true, false, UninstallOutcome.UninstalledRestartNeeded)]
    [InlineData(1602, true, true, UninstallOutcome.Cancelled)]
    [InlineData(1605, true, true, UninstallOutcome.Failed)]
    [InlineData(1603, true, true, UninstallOutcome.StillInstalled)]
    [InlineData(0, false, true, UninstallOutcome.StillInstalled)]
    [InlineData(1, false, false, UninstallOutcome.Uninstalled)] // registration gone: that is what counts
    public void Interprets_exit_codes_against_the_verified_state(int exit, bool msi, bool stillInstalled, UninstallOutcome expected)
    {
        var app = new InstalledApp { Id = "x", Kind = msi ? AppKind.Msi : AppKind.Win32, Class = AppClass.Application, Name = "X" };
        Assert.Equal(expected, UninstallService.Interpret(app, exit, msi, stillInstalled).Outcome);
    }
}
