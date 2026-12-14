using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace StorageCleaner.Tests;

/// <summary>
/// A throw-away folder under %TEMP%\StorageCleanerTests. Every test works only inside one of these.
/// Links created by tests always point inside the sandbox, so even a buggy traversal stays contained.
/// </summary>
public sealed partial class Sandbox : IDisposable
{
    public string Root { get; }
    private readonly List<string> _deniedDirs = [];

    public Sandbox()
    {
        Root = Path.Join(Path.GetTempPath(), "StorageCleanerTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string P(params string[] parts) => Path.Join([Root, .. parts]);

    public string Dir(params string[] parts)
    {
        var p = P(parts);
        Directory.CreateDirectory(p);
        return p;
    }

    public string File(long bytes, params string[] parts)
    {
        var p = P(parts);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        using var fs = new FileStream(p, FileMode.Create, FileAccess.Write);
        if (bytes > 0)
        {
            var chunk = new byte[Math.Min(bytes, 1 << 20)];
            Random.Shared.NextBytes(chunk);
            long left = bytes;
            while (left > 0)
            {
                int n = (int)Math.Min(left, chunk.Length);
                fs.Write(chunk, 0, n);
                left -= n;
            }
        }
        return p;
    }

    /// <summary>Creates a directory junction (no admin rights needed).</summary>
    public void Junction(string link, string target)
    {
        Run("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"");
        Assert.True(Directory.Exists(link), "junction was not created");
    }

    public void HardLink(string link, string existing)
    {
        Assert.True(CreateHardLink(link, existing, 0), $"CreateHardLink failed: {Marshal.GetLastPInvokeError()}");
    }

    /// <summary>Denies the current user permission to list <paramref name="dir"/>. Undone on dispose.</summary>
    public void DenyList(string dir)
    {
        var sid = WindowsIdentity.GetCurrent().User!.Value;
        Run("icacls.exe", $"\"{dir}\" /deny *{sid}:(RX)");
        _deniedDirs.Add(dir);
    }

    private static void Run(string exe, string args)
    {
        var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"{exe} {args} failed: {p.StandardError.ReadToEnd()}{p.StandardOutput.ReadToEnd()}");
    }

    public void Dispose()
    {
        var sid = WindowsIdentity.GetCurrent().User!.Value;
        foreach (var d in _deniedDirs)
        {
            try { Run("icacls.exe", $"\"{d}\" /remove:d *{sid}"); } catch { }
        }
        // Best effort, with retries: indexers/antivirus can hold a just-emptied folder open for a moment.
        for (int attempt = 0; attempt < 5 && Directory.Exists(Root); attempt++)
        {
            try { Directory.Delete(Root, recursive: true); }
            catch { Thread.Sleep(100); }
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLink(string newFile, string existing, nint security);
}
