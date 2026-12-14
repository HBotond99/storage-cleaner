using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Management.Deployment;
using StorageCleaner.Core.Deletion;
using StorageCleaner.Core.Util;

namespace StorageCleaner.Core.Apps;

public enum UninstallOutcome
{
    /// <summary>Verified: the app is no longer registered.</summary>
    Uninstalled,
    /// <summary>Verified gone from the registry, but Windows needs a restart to finish removing it.</summary>
    UninstalledRestartNeeded,
    /// <summary>The user cancelled (UAC prompt declined or the uninstaller was cancelled).</summary>
    Cancelled,
    /// <summary>The uninstaller finished but the app is still registered.</summary>
    StillInstalled,
    /// <summary>The user stopped waiting before the uninstaller finished; the app was still registered at that point.</summary>
    StoppedWaiting,
    /// <summary>It was already gone before anything ran.</summary>
    NotInstalled,
    /// <summary>The uninstaller could not be started or reported an error.</summary>
    Failed,
}

public sealed record UninstallResult
{
    public required InstalledApp App { get; init; }
    public required UninstallOutcome Outcome { get; init; }
    public required string Message { get; init; }
    public int? ExitCode { get; init; }
    /// <summary>Measured free-space change on the app's drive (other programs can affect it too).</summary>
    public DriveSpaceChange? Space { get; init; }
    /// <summary>The install folder still exists after a verified uninstall (left-over files).</summary>
    public string? LeftoverFolder { get; init; }

    public bool Succeeded => Outcome is UninstallOutcome.Uninstalled or UninstallOutcome.UninstalledRestartNeeded;
    /// <summary>Space freed as measured on the drive; only reported for a verified uninstall.</summary>
    public long BytesFreed => Succeeded && Space is { Delta: > 0 } s ? s.Delta : 0;
}

/// <summary>
/// Uninstalls apps only through their proper mechanism: Windows Installer for MSI products, the registered
/// uninstaller for other desktop apps, the package manager for Store apps. App folders are never deleted directly.
/// Success is only reported after checking that the app is no longer registered.
/// </summary>
public sealed class UninstallService
{
    /// <summary>How long to wait for an uninstaller (and any process it started) before giving up waiting.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(30);
    /// <summary>After the uninstaller and its children have exited, how long to wait for the registration to disappear.</summary>
    public TimeSpan SettleTime { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Window style for the started uninstaller. Tests hide it; real uninstallers must be visible.</summary>
    public ProcessWindowStyle WindowStyle { get; init; } = ProcessWindowStyle.Normal;
    /// <summary>Checks whether an app is still registered (replaceable for tests).</summary>
    public Func<InstalledApp, bool> IsStillInstalled { get; init; } = AppCatalog.IsStillInstalled;

    /// <param name="stopWaiting">Cancel to stop waiting. It never kills the uninstaller; the result says what is known.</param>
    public async Task<UninstallResult> UninstallAsync(InstalledApp app, IProgress<string>? progress = null, CancellationToken stopWaiting = default)
    {
        if (app.CannotUninstallReason is { } reason)
            return Result(app, UninstallOutcome.Failed, $"Not uninstalled: {reason}");
        if (!IsStillInstalled(app))
            return Result(app, UninstallOutcome.NotInstalled, "It is no longer installed. Nothing was run.");

        string drive = Path.GetPathRoot(app.InstallLocation ?? Environment.SystemDirectory)!;
        long freeBefore = FreeSpace(drive);

        var result = app.Kind switch
        {
            AppKind.Store => await RemovePackageAsync(app, progress, stopWaiting),
            AppKind.Msi => await RunAndVerifyAsync(app, "msiexec.exe", $"/x {app.ProductCode!.Value:B}", msi: true, progress, stopWaiting),
            _ => await RunRegisteredUninstallerAsync(app, progress, stopWaiting),
        };

        long freeAfter = FreeSpace(drive);
        string? leftover = result.Succeeded && app.InstallLocation is { } loc && Directory.Exists(PathUtil.ToExtended(loc)) ? loc : null;
        return result with
        {
            Space = freeBefore >= 0 && freeAfter >= 0 ? new DriveSpaceChange(drive, freeBefore, freeAfter) : null,
            LeftoverFolder = leftover,
        };
    }

    private Task<UninstallResult> RunRegisteredUninstallerAsync(InstalledApp app, IProgress<string>? progress, CancellationToken stopWaiting)
    {
        if (Win32AppSource.SplitCommand(app.UninstallCommand!) is not { } cmd)
            return Task.FromResult(Result(app, UninstallOutcome.Failed, "The registered uninstall command is empty."));
        // Some entries register an msiexec command without being marked as Windows Installer products.
        bool msi = Path.GetFileName(cmd.FileName).Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase)
                   || Path.GetFileName(cmd.FileName).Equals("msiexec", StringComparison.OrdinalIgnoreCase);
        return RunAndVerifyAsync(app, cmd.FileName, cmd.Arguments, msi, progress, stopWaiting);
    }

    private async Task<UninstallResult> RunAndVerifyAsync(InstalledApp app, string file, string args, bool msi,
        IProgress<string>? progress, CancellationToken stopWaiting)
    {
        Process? process;
        try
        {
            progress?.Report("Starting the uninstaller…");
            process = Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = true, WindowStyle = WindowStyle });
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED: UAC prompt declined
        {
            return Result(app, UninstallOutcome.Cancelled, "Cancelled: administrator permission was not given. Nothing was changed.");
        }
        catch (Win32Exception ex)
        {
            return Result(app, UninstallOutcome.Failed, $"The uninstaller could not be started ({file}): {ex.Message}");
        }
        if (process is null)
            return Result(app, UninstallOutcome.Failed, "Windows did not start a process for the uninstaller.");

        using (process)
        {
            var deadline = DateTime.UtcNow + Timeout;
            int rootId = process.Id;
            DateTime rootStart = SafeStartTime(process) ?? DateTime.Now.AddSeconds(-5);
            var tracked = new HashSet<int>(); // descendants seen so far (kept, so grandchildren of exited children are found)
            int? exitCode = null;
            try
            {
                progress?.Report("Waiting for the uninstaller to finish. Follow its steps if it asks anything.");
                await process.WaitForExitAsync(stopWaiting).WaitAsync(Remaining(deadline), stopWaiting);
                exitCode = process.ExitCode;

                // Many uninstallers copy themselves elsewhere, start the copy and exit at once: wait for those children too.
                while (true)
                {
                    var alive = ProcessTree.AliveDescendants(rootId, tracked, rootStart);
                    if (alive.Count == 0) break;
                    progress?.Report("Waiting for the uninstaller to finish (it continues in another window).");
                    foreach (var id in alive) tracked.Add(id);
                    if (!IsStillInstalled(app)) break;
                    await Task.Delay(1000, stopWaiting);
                    if (DateTime.UtcNow > deadline) throw new TimeoutException();
                }

                // The registration can disappear a moment after the uninstaller exits.
                var settle = DateTime.UtcNow + SettleTime;
                while (IsStillInstalled(app) && DateTime.UtcNow < settle) await Task.Delay(500, stopWaiting);
            }
            catch (OperationCanceledException)
            {
                bool gone = !IsStillInstalled(app);
                return gone
                    ? Result(app, UninstallOutcome.Uninstalled, "Uninstalled (verified: it is no longer registered).")
                    : Result(app, UninstallOutcome.StoppedWaiting,
                        "You stopped waiting before the uninstaller finished. It was still installed at that moment; the uninstaller may still be running.");
            }
            catch (TimeoutException)
            {
                return Result(app, UninstallOutcome.StoppedWaiting,
                    $"The uninstaller has not finished after {Timeout.TotalMinutes:N0} minutes. The app is still registered.");
            }

            bool stillThere = IsStillInstalled(app);
            return Interpret(app, exitCode, msi, stillThere);
        }
    }

    /// <summary>Turns an exit code and the verified registration state into an outcome. Registration state wins.</summary>
    internal static UninstallResult Interpret(InstalledApp app, int? exitCode, bool msi, bool stillInstalled)
    {
        if (!stillInstalled)
        {
            bool restart = exitCode is 3010 or 1641;
            return Result(app, restart ? UninstallOutcome.UninstalledRestartNeeded : UninstallOutcome.Uninstalled,
                restart ? "Uninstalled (verified: it is no longer registered). Restart Windows to finish removing it."
                        : "Uninstalled (verified: it is no longer registered).", exitCode);
        }
        if (msi && exitCode is 1602)
            return Result(app, UninstallOutcome.Cancelled, "Cancelled in Windows Installer. Nothing was removed.", exitCode);
        if (msi && exitCode is 1605)
            return Result(app, UninstallOutcome.Failed,
                "Windows Installer says this product is not installed, but its registry entry is still there (a broken registration).", exitCode);
        if (exitCode is 3010 or 1641)
            return Result(app, UninstallOutcome.StillInstalled,
                "The uninstaller finished and asked for a restart; the app is still registered until then.", exitCode);
        string code = exitCode is null or 0 ? "" : $" (exit code {exitCode}{(msi ? ": " + NativeFs.Message(exitCode.Value) : "")})";
        return Result(app, UninstallOutcome.StillInstalled,
            $"The uninstaller finished, but the app is still installed{code}. It may have been cancelled, or it may need a restart.", exitCode);
    }

    private static async Task<UninstallResult> RemovePackageAsync(InstalledApp app, IProgress<string>? progress, CancellationToken stopWaiting)
    {
        var pm = new PackageManager();
        progress?.Report("Removing the app package…");
        DeploymentResult r;
        try
        {
            var op = pm.RemovePackageAsync(app.PackageFullName!);
            op.Progress = (_, p) => progress?.Report($"Removing the app package… {p.percentage}%");
            r = await op.AsTask(stopWaiting);
        }
        catch (OperationCanceledException)
        {
            return PackagedAppSource.IsStillRegistered(app)
                ? Result(app, UninstallOutcome.StoppedWaiting, "You stopped waiting; the package was still installed at that moment.")
                : Result(app, UninstallOutcome.Uninstalled, "Uninstalled (verified: the package is no longer installed).");
        }
        catch (COMException ex)
        {
            return Result(app, UninstallOutcome.Failed, $"Windows could not remove the package: {ex.Message}");
        }
        if (PackagedAppSource.IsStillRegistered(app))
        {
            string why = r.ExtendedErrorCode is { } e && e.HResult != 0 ? $" {r.ErrorText} (0x{e.HResult:X8})" : "";
            return Result(app, UninstallOutcome.Failed, $"The package is still installed.{why}");
        }
        return Result(app, UninstallOutcome.Uninstalled, "Uninstalled (verified: the package is no longer installed).");
    }

    private static TimeSpan Remaining(DateTime deadline)
    {
        var left = deadline - DateTime.UtcNow;
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    private static DateTime? SafeStartTime(Process p)
    {
        try { return p.StartTime; }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { return null; }
    }

    private static UninstallResult Result(InstalledApp app, UninstallOutcome outcome, string message, int? exitCode = null)
        => new() { App = app, Outcome = outcome, Message = message, ExitCode = exitCode };

    private static long FreeSpace(string root)
    {
        try { return new DriveInfo(root).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return -1; }
    }
}

/// <summary>Finds running processes started (directly or indirectly) by a set of processes, even after those exited.</summary>
internal static partial class ProcessTree
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public nint th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(nint snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(nint snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint h);

    /// <summary>
    /// Running descendants of <paramref name="root"/>: processes it started, processes those started, and so on, also
    /// after the intermediate ones exited (pass the descendants seen earlier in <paramref name="seen"/>). New processes
    /// that started before <paramref name="notBefore"/> are ignored, so a reused process ID is not mistaken for a child.
    /// </summary>
    public static List<int> AliveDescendants(int root, IReadOnlySet<int> seen, DateTime notBefore)
    {
        var parentOf = new Dictionary<int, int>();
        nint snap = CreateToolhelp32Snapshot(0x2 /* TH32CS_SNAPPROCESS */, 0);
        if (snap == -1) return [];
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (Process32FirstW(snap, ref e))
                do parentOf[(int)e.th32ProcessID] = (int)e.th32ParentProcessID;
                while (Process32NextW(snap, ref e));
        }
        finally { CloseHandle(snap); }

        var known = new HashSet<int>(seen) { root };
        bool added = true;
        while (added)
        {
            added = false;
            foreach (var (pid, parent) in parentOf)
            {
                if (known.Contains(pid) || !known.Contains(parent)) continue;
                if (StartedBefore(pid, notBefore)) continue;
                known.Add(pid);
                added = true;
            }
        }
        return parentOf.Keys.Where(pid => pid != root && known.Contains(pid)).ToList();
    }

    private static bool StartedBefore(int pid, DateTime notBefore)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.StartTime < notBefore.AddSeconds(-1);
        }
        catch (Exception ex) when (ex is ArgumentException or Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return false; // can't tell (e.g. an elevated process): assume it is ours
        }
    }
}
