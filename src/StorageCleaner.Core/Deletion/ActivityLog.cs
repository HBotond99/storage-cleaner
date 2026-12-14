using System.Text.Json;
using System.Text.Json.Serialization;

namespace StorageCleaner.Core.Deletion;

public sealed record ActivityEntry
{
    public required DateTime TimeUtc { get; init; }
    /// <summary>"Recycle", "Delete", "DeleteAtRestart", "EmptyRecycleBin" (later also "Uninstall").</summary>
    public required string Operation { get; init; }
    public required string Path { get; init; }
    public required string Outcome { get; init; }
    public long BytesFreed { get; init; }
    public long BytesRecycled { get; init; }
    public string Message { get; init; } = "";
}

/// <summary>
/// Append-only record of every deletion attempt and its real outcome, stored as JSON lines in
/// <c>%LOCALAPPDATA%\StorageCleaner\activity.jsonl</c>. Thread-safe within the process.
/// </summary>
public sealed class ActivityLog
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };
    private readonly object _gate = new();

    public ActivityLog(string? file = null)
    {
        File = file ?? System.IO.Path.Join(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StorageCleaner", "activity.jsonl");
    }

    public string File { get; }

    public void Append(IEnumerable<ActivityEntry> entries)
    {
        var lines = entries.Select(e => JsonSerializer.Serialize(e, Json)).ToList();
        if (lines.Count == 0) return;
        lock (_gate)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(File)!);
            System.IO.File.AppendAllLines(File, lines);
        }
    }

    public void Record(DeletionReport report)
    {
        string op = report.Mode == DeletionMode.RecycleBin ? "Recycle" : "Delete";
        Append(report.Results.Select(r => FromResult(r, op)));
    }

    public static ActivityEntry FromResult(DeletionItemResult r, string op) => new()
    {
        TimeUtc = DateTime.UtcNow,
        Operation = r.Outcome == DeletionOutcome.PendingReboot ? "DeleteAtRestart" : op,
        Path = r.Item.Path,
        Outcome = r.Outcome.ToString(),
        BytesFreed = r.BytesFreed,
        BytesRecycled = r.BytesRecycled,
        Message = r.Message,
    };

    /// <summary>Most recent entries first. Corrupt lines are skipped.</summary>
    public IReadOnlyList<ActivityEntry> ReadRecent(int max = 2000)
    {
        string[] lines;
        lock (_gate)
        {
            if (!System.IO.File.Exists(File)) return [];
            lines = System.IO.File.ReadAllLines(File);
        }
        var list = new List<ActivityEntry>();
        for (int i = lines.Length - 1; i >= 0 && list.Count < max; i--)
        {
            try
            {
                if (JsonSerializer.Deserialize<ActivityEntry>(lines[i], Json) is { } e) list.Add(e);
            }
            catch (JsonException) { }
        }
        return list;
    }
}
