using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;

namespace StorageCleaner.Core.Platform;

public static class ElevationService
{
    public static bool IsElevated { get; } = ComputeIsElevated();

    private static bool ComputeIsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>
    /// Starts a new elevated instance of the current executable (shows the UAC prompt).
    /// Returns false if the user declined the prompt.
    /// </summary>
    public static bool TryRestartElevated()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot determine the executable path.");
        try
        {
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas" });
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED: user said no
        {
            return false;
        }
    }

    /// <summary>Opens File Explorer with the item selected.</summary>
    public static void RevealInExplorer(string path)
    {
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
    }
}
