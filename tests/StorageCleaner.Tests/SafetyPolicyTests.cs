using StorageCleaner.Core.Safety;
using StorageCleaner.Core.Util;

namespace StorageCleaner.Tests;

public sealed class SafetyPolicyTests
{
    private static readonly SafetyPolicy Policy = new(new KnownLocations
    {
        WindowsDir = @"C:\Windows",
        ProgramFiles = @"C:\Program Files",
        ProgramFilesX86 = @"C:\Program Files (x86)",
        ProgramData = @"C:\ProgramData",
        UsersRoot = @"C:\Users",
        UserProfile = @"C:\Users\me",
        AppDataRoaming = @"C:\Users\me\AppData\Roaming",
        AppDataLocal = @"C:\Users\me\AppData\Local",
        UserTemp = @"C:\Users\me\AppData\Local\Temp",
        ApplicationDir = @"C:\Tools\StorageCleaner",
        UserShellFolders = [@"C:\Users\me\Documents", @"C:\Users\me\Downloads", @"C:\Users\me\Desktop"],
    });

    [Theory]
    [InlineData(@"C:\", true)]
    [InlineData(@"D:\", true)]
    [InlineData(@"C:\Windows", true)]
    [InlineData(@"C:\Windows\System32\kernel32.dll", false)]
    [InlineData(@"c:\WINDOWS\WinSxS", true)]
    [InlineData(@"C:\System Volume Information", true)]
    [InlineData(@"D:\$Recycle.Bin\S-1-5-21", true)]
    [InlineData(@"C:\pagefile.sys", false)]
    [InlineData(@"C:\hiberfil.sys", false)]
    [InlineData(@"E:\swapfile.sys", false)]
    [InlineData(@"C:\Program Files", true)]
    [InlineData(@"C:\Program Files\WindowsApps\Some.App_1.0", true)]
    [InlineData(@"C:\Users", true)]
    [InlineData(@"C:\Users\me", true)]
    [InlineData(@"C:\Users\me\AppData", true)]      // contains AppData\Local and Roaming
    [InlineData(@"C:\Users\me\AppData\Local", true)]
    [InlineData(@"C:\Users\me\Documents", true)]
    [InlineData(@"C:\Users\me\Downloads", true)]
    [InlineData(@"C:\Tools\StorageCleaner\StorageCleaner.exe", false)]
    [InlineData(@"C:\Tools", true)]                  // contains this application
    [InlineData(@"\\?\C:\Windows\notepad.exe", false)] // extended prefix cannot bypass
    [InlineData(@"C:\Windows\..\Windows\System32", true)] // traversal cannot bypass
    public void Blocked(string path, bool isDir)
    {
        var v = Policy.Evaluate(path, isDir);
        Assert.Equal(SafetyLevel.Blocked, v.Level);
        Assert.False(string.IsNullOrWhiteSpace(v.Reason));
    }

    [Theory]
    [InlineData(@"C:\Program Files\Vendor\App", true)]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\Game", true)]
    [InlineData(@"C:\ProgramData\Package Cache", true)]
    [InlineData(@"C:\Users\me\AppData\Local\Spotify\Storage", true)]
    [InlineData(@"C:\Users\me\AppData\Roaming\Code\Cache", true)]
    [InlineData(@"C:\Users\someoneelse\Videos\film.mkv", false)]
    [InlineData(@"C:\Windows\Temp\installer.log", false)]
    [InlineData(@"D:\Games\setup.exe", false)]
    [InlineData(@"C:\Users\me\Documents\tool.dll", false)]
    public void Caution(string path, bool isDir)
        => Assert.Equal(SafetyLevel.Caution, Policy.Evaluate(path, isDir).Level);

    [Theory]
    [InlineData(@"C:\Users\me\Downloads\movie.mkv", false)]
    [InlineData(@"C:\Users\me\Documents\Old Projects", true)]
    [InlineData(@"C:\Users\me\AppData\Local\Temp\abc", true)]
    [InlineData(@"D:\Backups\2019", true)]
    [InlineData(@"D:\Photos\img.jpg", false)]
    [InlineData(@"C:\Users\me\Windows", true)]       // name lookalike, not the real Windows dir
    [InlineData(@"C:\Program Files Backup\x", true)]  // prefix lookalike, not Program Files
    public void Normal(string path, bool isDir)
        => Assert.Equal(SafetyLevel.Normal, Policy.Evaluate(path, isDir).Level);

    [Fact]
    public void Registered_install_locations_need_caution()
    {
        var p = new SafetyPolicy(Policy.Locations);
        Assert.Equal(SafetyLevel.Normal, p.Evaluate(@"D:\Apps\Blender\blender.dat", false).Level);
        p.AddCautionRoots([@"D:\Apps\Blender\"]);
        Assert.Equal(SafetyLevel.Caution, p.Evaluate(@"D:\Apps\Blender\blender.dat", false).Level);
    }

    [Fact]
    public void Default_policy_protects_this_machines_real_locations()
    {
        var p = SafetyPolicy.CreateDefault();
        Assert.Equal(SafetyLevel.Blocked, p.Evaluate(Environment.GetFolderPath(Environment.SpecialFolder.Windows), true).Level);
        Assert.Equal(SafetyLevel.Blocked, p.Evaluate(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), true).Level);
        Assert.Equal(SafetyLevel.Blocked, p.Evaluate(AppContext.BaseDirectory, true).Level);
        Assert.Equal(SafetyLevel.Normal, p.Evaluate(Path.Join(Path.GetTempPath(), "x.tmp"), false).Level);
    }

    [Theory]
    [InlineData(@"C:\a\b\", @"C:\a\b")]
    [InlineData(@"c:/a/b", @"c:\a\b")]
    [InlineData(@"\\?\C:\a", @"C:\a")]
    [InlineData(@"C:", null)] // drive-relative: resolves against current dir; only check no throw
    [InlineData(@"D:\", @"D:\")]
    public void Normalize(string input, string? expected)
    {
        var n = PathUtil.Normalize(input);
        if (expected != null) Assert.Equal(expected, n);
    }

    [Theory]
    [InlineData(@"C:\a\b", @"C:\a", true)]
    [InlineData(@"C:\a", @"C:\a", true)]
    [InlineData(@"C:\ab", @"C:\a", false)]
    [InlineData(@"C:\a\b", @"C:\", true)]
    [InlineData(@"C:\A\B", @"c:\a", true)]
    public void IsSameOrUnder(string path, string root, bool expected)
        => Assert.Equal(expected, PathUtil.IsSameOrUnder(path, root));
}
