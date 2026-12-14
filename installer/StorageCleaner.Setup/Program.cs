using System.Diagnostics;

namespace StorageCleaner.Setup;

/// <summary>
/// StorageCleaner-Setup.exe                         interactive install (or update)
/// StorageCleaner-Setup.exe /quiet [/dir=PATH] [/desktop]          silent install (exit code 0 = success)
/// Uninstall.exe /uninstall [/quiet] [/removedata]   uninstall (re-launches itself from %TEMP% so it can delete the folder;
///                                                   the installed-apps entry disappears when it succeeded)
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        bool quiet = Has(args, "/quiet");
        string? dirArg = args.FirstOrDefault(a => a.StartsWith("/dir=", StringComparison.OrdinalIgnoreCase))?[5..].Trim('"');
        string self = Environment.ProcessPath!;
        try
        {
            if (Has(args, "/uninstall"))
            {
                var installed = Installer.FindInstalled();
                string dir = dirArg ?? installed?.InstallDir ?? Path.GetDirectoryName(self)!;
                // Running from the folder being removed would lock it: continue from a temporary copy.
                if (!Has(args, "/fromtemp") && IsUnder(self, dir))
                {
                    string temp = Path.Join(Path.GetTempPath(), $"StorageCleaner-Uninstall-{Guid.NewGuid():N}.exe");
                    File.Copy(self, temp);
                    var psi = new ProcessStartInfo(temp) { UseShellExecute = false };
                    foreach (var a in args) psi.ArgumentList.Add(a);
                    psi.ArgumentList.Add("/fromtemp");
                    psi.ArgumentList.Add($"/dir={dir}");
                    psi.ArgumentList.Add($"/parent={Environment.ProcessId}");
                    // Exit at once: this exe lives in the folder being removed, so it must not stay running.
                    // (Callers verify the result through the installed-apps entry, as Windows does.)
                    Process.Start(psi)!.Dispose();
                    return 0;
                }
                WaitForParent(args);
                int code = quiet ? QuietUninstall(dir, Has(args, "/removedata")) : RunForm(new SetupForm(SetupForm.Mode.Uninstall, dir));
                if (Has(args, "/fromtemp")) DeleteSelfLater(self);
                return code;
            }

            // The app needs Windows 11 (build 22000 or later); say so instead of installing something that won't start.
            if (Environment.OSVersion.Version.Build < 22000)
            {
                const string message = "Storage Cleaner needs Windows 11. This PC runs an older version of Windows, so nothing was installed.";
                if (quiet) { Console.Error.WriteLine(message); return 4; }
                MessageBox.Show(message, "Storage Cleaner Setup", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 4;
            }
            string target = dirArg ?? Installer.FindInstalled()?.InstallDir ?? Installer.DefaultInstallDir;
            return quiet ? QuietInstall(target, Has(args, "/desktop")) : RunForm(new SetupForm(SetupForm.Mode.Install, target));
        }
        catch (Exception ex) when (quiet)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    /// <summary>The temporary copy waits for the original uninstaller (in the install folder) to exit and unlock its file.</summary>
    private static void WaitForParent(string[] args)
    {
        string? pid = args.FirstOrDefault(a => a.StartsWith("/parent=", StringComparison.OrdinalIgnoreCase))?[8..];
        if (!int.TryParse(pid, out int id)) return;
        try { using var parent = Process.GetProcessById(id); parent.WaitForExit(15_000); }
        catch (ArgumentException) { } // already gone
    }

    private static bool Has(string[] args, string flag) => args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));

    private static bool IsUnder(string file, string dir) =>
        Path.GetFullPath(file).StartsWith(Path.GetFullPath(dir).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    private static int RunForm(SetupForm form)
    {
        Application.Run(form);
        return form.ExitCode;
    }

    private static int QuietInstall(string dir, bool desktop)
    {
        using var payload = Installer.OpenPayload() ?? throw new InvalidOperationException("This setup contains no program files.");
        if (Installer.RunningFrom(dir).Count > 0) throw new InvalidOperationException("Storage Cleaner is running; close it first.");
        Installer.Install(new InstallOptions { InstallDir = dir, DesktopShortcut = desktop }, payload, Environment.ProcessPath!);
        return 0;
    }

    private static int QuietUninstall(string dir, bool removeData)
    {
        if (Installer.RunningFrom(dir).Count > 0) { Console.Error.WriteLine("Storage Cleaner is running; close it first."); return 2; }
        var problems = Installer.Uninstall(new InstallOptions { InstallDir = dir }, removeData);
        foreach (var p in problems) Console.Error.WriteLine(p);
        return problems.Count == 0 ? 0 : 3;
    }

    /// <summary>The temporary uninstaller copy removes itself a moment after it exits.</summary>
    private static void DeleteSelfLater(string self)
    {
        try
        {
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping -n 3 127.0.0.1 >nul & del /f /q \"{self}\"")
            {
                CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden,
            });
        }
        catch (System.ComponentModel.Win32Exception) { } // a leftover file in %TEMP% is harmless
    }
}
