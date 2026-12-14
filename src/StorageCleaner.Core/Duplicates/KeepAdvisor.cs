using System.Text.RegularExpressions;
using StorageCleaner.Core.Safety;
using StorageCleaner.Core.Util;

namespace StorageCleaner.Core.Duplicates;

/// <summary>
/// Suggests which copy of a duplicate group to keep. It is only a suggestion: nothing is marked for deletion until
/// the user applies it. Preference order: a copy in Documents/Pictures/Videos/Music over Downloads/Desktop/temp; a
/// name that doesn't look like a copy ("(1)", "- Copy", "Copy of"); the shorter path; the oldest creation time.
/// If any copy is in a program or system folder, keeping all copies is suggested instead.
/// </summary>
public sealed partial class KeepAdvisor
{
    private readonly (string Root, string Label)[] _preferred;
    private readonly (string Root, string Label)[] _discouraged;

    public KeepAdvisor(IEnumerable<(string Root, string Label)> preferred, IEnumerable<(string Root, string Label)> discouraged)
    {
        _preferred = Normalize(preferred);
        _discouraged = Normalize(discouraged);
    }

    public static KeepAdvisor ForCurrentUser(SafetyPolicy policy)
    {
        static string F(Environment.SpecialFolder f) => Environment.GetFolderPath(f, Environment.SpecialFolderOption.DoNotVerify);
        var loc = policy.Locations;
        var downloads = loc.UserShellFolders.Where(p => p.EndsWith("Downloads", StringComparison.OrdinalIgnoreCase))
            .Append(Path.Join(loc.UserProfile, "Downloads"));
        return new KeepAdvisor(
            [
                (F(Environment.SpecialFolder.MyDocuments), "Documents"),
                (F(Environment.SpecialFolder.MyPictures), "Pictures"),
                (F(Environment.SpecialFolder.MyVideos), "Videos"),
                (F(Environment.SpecialFolder.MyMusic), "Music"),
            ],
            [
                .. downloads.Select(d => (d, "Downloads")),
                (F(Environment.SpecialFolder.DesktopDirectory), "Desktop"),
                (loc.UserTemp, "a temp folder"),
                (Path.Join(loc.WindowsDir, "Temp"), "a temp folder"),
            ]);
    }

    private static (string, string)[] Normalize(IEnumerable<(string Root, string Label)> roots) => roots
        .Where(r => !string.IsNullOrWhiteSpace(r.Root))
        .Select(r => { try { return (PathUtil.Normalize(r.Root), r.Label); } catch { return ((string?)null, r.Label); } })
        .Where(r => r.Item1 is not null)
        .Select(r => (r.Item1!, r.Label))
        .DistinctBy(r => r.Item1, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    // "name (1).ext", "name - Copy.ext", "name - Copy (2).ext", "Copy of name", "name copy.ext", Hungarian "- Másolat".
    [GeneratedRegex(@"(\s\(\d+\)$)|(\s-\s(Copy|Másolat)(\s\(\d+\))?$)|(^(Copy|Copy \(\d+\)) of\s)|(^Másolat\s-\s)|(\scopy(\s\d+)?$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CopyName();

    public static bool LooksLikeCopy(string fileName) => CopyName().IsMatch(Path.GetFileNameWithoutExtension(fileName));

    private int LocationRank(string path, out string? label)
    {
        foreach (var (root, l) in _preferred)
            if (PathUtil.IsStrictlyUnder(path, root)) { label = l; return 0; }
        foreach (var (root, l) in _discouraged)
            if (PathUtil.IsStrictlyUnder(path, root)) { label = l; return 2; }
        label = null;
        return 1;
    }

    public void Advise(DuplicateGroup group)
    {
        group.Suggested = null;
        group.SuggestionReason = null;
        group.Warning = null;
        if (group.Copies.Count < 2) return;

        var protectedCopies = group.Copies.Where(c => c.InAppOrSystemArea).ToList();
        if (protectedCopies.Count > 0)
        {
            group.Warning = (protectedCopies.Count == 1 ? $"A copy is in a program or system folder ({protectedCopies[0].Folder})."
                    : $"{protectedCopies.Count} copies are in program or system folders.")
                + " Programs expect their files to stay where they are, so keeping all copies is suggested.";
            return;
        }

        var ranked = group.Copies
            .Select(c => (Copy: c, Loc: LocationRank(c.Path, out var label), Label: label, Copyish: LooksLikeCopy(c.Name)))
            .OrderBy(x => x.Loc)
            .ThenBy(x => x.Copyish)
            .ThenBy(x => x.Copy.Path.Length)
            .ThenBy(x => x.Copy.CreationFileTime == 0 ? long.MaxValue : x.Copy.CreationFileTime)
            .ThenBy(x => x.Copy.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var best = ranked[0];
        var next = ranked[1];
        group.Suggested = best.Copy;
        group.SuggestionReason =
            best.Loc != next.Loc ? (best.Loc == 0 ? $"It is in your {best.Label} folder." : $"The other copies are in {next.Label ?? "less permanent places"}.")
            : best.Copyish != next.Copyish ? "Its name doesn't look like a copy."
            : best.Copy.Path.Length != next.Copy.Path.Length ? "It has the shortest path."
            : best.Copy.CreationFileTime != next.Copy.CreationFileTime && best.Copy.CreationFileTime != 0 ? "It is the oldest copy."
            : "The copies are equally good; this is the first by name.";
    }
}
