using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using StorageCleaner.App.Controls;
using StorageCleaner.Core.Deletion;
using StorageCleaner.Core.Scanning;
using StorageCleaner.Core.Util;

namespace StorageCleaner.App.ViewModels;

/// <summary>One line in the delete dialog: an item to delete, a protected item, or a result with a problem.</summary>
public sealed class DeletionRowViewModel
{
    private enum Tone { Normal, Caution, Critical, Good }

    private DeletionRowViewModel(string path, bool isDirectory, string sizeText, string note, Tone tone, string? glyph = null)
    {
        Path = path;
        Name = System.IO.Path.GetFileName(path) is { Length: > 0 } n ? n : path;
        Location = System.IO.Path.GetDirectoryName(path) ?? "";
        SizeText = sizeText;
        Note = note;
        Glyph = glyph ?? (isDirectory ? "" : "");
        NoteBrush = tone switch
        {
            Tone.Caution => Brush("SystemFillColorCautionBrush"),
            Tone.Critical => Brush("SystemFillColorCriticalBrush"),
            Tone.Good => Brush("SystemFillColorSuccessBrush"),
            _ => Brush("TextFillColorSecondaryBrush"),
        };
        GlyphBrush = tone is Tone.Caution or Tone.Critical ? NoteBrush : CategoryPalette.BrushOf(isDirectory ? FileCategory.Folder : FileCategory.Other);
    }

    public string Path { get; }
    public string Name { get; }
    public string Location { get; }
    public string SizeText { get; }
    public string Note { get; }
    public bool HasNote => Note.Length > 0;
    public string Glyph { get; }
    public Brush NoteBrush { get; }
    public Brush GlyphBrush { get; }

    public static DeletionRowViewModel ForPlanned(PlannedItem item)
    {
        var c = item.Candidate;
        var notes = new List<string>();
        if (item.IsCaution && item.Verdict.Reason is { Length: > 0 } reason) notes.Add("Caution: " + reason);
        notes.AddRange(item.Notes);
        string size = c.SizeUnknown ? "unknown" : c.IsLink ? "link" : ByteSize.Format(c.SizeOnDisk);
        return new DeletionRowViewModel(item.Path, c.IsDirectory, size, string.Join(" ", notes), item.IsCaution ? Tone.Caution : Tone.Normal);
    }

    public static DeletionRowViewModel ForBlocked(PlannedItem item) =>
        new(item.Path, item.Candidate.IsDirectory, "",
            string.Join(" ", new[] { item.Verdict.Reason, item.Verdict.Advice }.Where(s => !string.IsNullOrWhiteSpace(s))),
            Tone.Critical, "");

    public static DeletionRowViewModel ForResult(DeletionItemResult r)
    {
        var tone = r.Outcome switch
        {
            DeletionOutcome.PendingReboot => Tone.Caution,
            DeletionOutcome.Skipped or DeletionOutcome.NotRecycled => Tone.Caution,
            DeletionOutcome.Deleted or DeletionOutcome.Recycled => Tone.Good,
            _ => Tone.Critical,
        };
        string label = r.Outcome switch
        {
            DeletionOutcome.PartiallyDeleted => "Partly deleted",
            DeletionOutcome.PendingReboot => "Pending restart",
            DeletionOutcome.NotRecycled => "Not moved",
            _ => r.Outcome.ToString(),
        };
        var note = r.Message;
        var firstFailures = r.Failures.Where(f => f.Path != r.Item.Path).Take(3).ToList();
        if (firstFailures.Count > 0)
            note += "\n" + string.Join("\n", firstFailures.Select(f => $"• {f.Path}: {f.Message}"))
                  + (r.Failures.Count > 3 ? $"\n• … and {r.Failures.Count - 3:N0} more" : "");
        return new DeletionRowViewModel(r.Item.Path, r.Item.Candidate.IsDirectory, label, note, tone);
    }

    private static Brush Brush(string key) => ThemeBrushes.Get(key);
}
