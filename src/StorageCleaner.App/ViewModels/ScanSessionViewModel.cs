using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using StorageCleaner.Core.Deletion;
using StorageCleaner.Core.Scanning;
using StorageCleaner.Core.Util;

namespace StorageCleaner.App.ViewModels;

/// <summary>
/// Owns the one active scan and the current scan tree. Shared by every page; drives the status strip.
/// Progress is polled from lock-free counters at 10 Hz, so a scan never floods the UI thread.
/// The tree is only mutated on the UI thread.
/// </summary>
public sealed partial class ScanSessionViewModel : ObservableObject
{
    private readonly DispatcherQueueTimer _timer;
    private readonly Stopwatch _elapsed = new();
    private ScanProgress? _progress;
    private PauseGate? _gate;
    private CancellationTokenSource? _cts;
    private string _scanLabel = "";
    private Task _pendingSave = Task.CompletedTask;

    public ScanSessionViewModel(DispatcherQueue dispatcher)
    {
        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(100);
        _timer.Tick += (_, _) => UpdateLiveStatus();
        StatusTitle = "";
        StatusDetail = "";
        CurrentPath = "";
    }

    /// <summary>Raised on the UI thread when a new tree is available (fresh scan or loaded from cache).</summary>
    public event EventHandler<ScanResult>? ScanFinished;

    /// <summary>Raised on the UI thread after a folder's contents changed in the current tree (argument: that folder).</summary>
    public event EventHandler<FsNode>? TreeChanged;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TogglePauseCommand), nameof(CancelCommand))]
    public partial bool IsScanning { get; set; }

    [ObservableProperty] public partial bool IsPaused { get; set; }
    [ObservableProperty] public partial bool HasStatus { get; set; }
    [ObservableProperty] public partial bool IsError { get; set; }
    [ObservableProperty] public partial string StatusTitle { get; set; }
    [ObservableProperty] public partial string StatusDetail { get; set; }
    [ObservableProperty] public partial string CurrentPath { get; set; }
    [ObservableProperty] public partial ScanResult? LastResult { get; set; }
    [ObservableProperty] public partial bool IsFromCache { get; set; }

    public string PauseButtonText => IsPaused ? "Resume" : "Pause";
    public string PauseButtonGlyph => IsPaused ? "" : "";

    partial void OnIsPausedChanged(bool value)
    {
        OnPropertyChanged(nameof(PauseButtonText));
        OnPropertyChanged(nameof(PauseButtonGlyph));
    }

    /// <summary>Loads the most recent saved scan, if any. Called once at startup.</summary>
    public async Task LoadCachedAsync()
    {
        if (IsScanning || LastResult is not null) return;
        IsScanning = true;
        HasStatus = true;
        StatusTitle = "Loading the last saved scan…";
        StatusDetail = "";
        try
        {
            var cached = await Task.Run(() => ScanCache.TryLoadLatest());
            if (cached is null)
            {
                HasStatus = false;
                return;
            }
            IsFromCache = true;
            LastResult = cached;
            StatusTitle = $"Loaded saved scan of {cached.RootPath}";
            StatusDetail = $"Scanned {cached.StartedUtc.ToLocalTime():g} ({Ago(cached.StartedUtc)}). " +
                           "Files changed since then are not reflected; scan again or refresh a folder for current numbers.";
            ScanFinished?.Invoke(this, cached);
        }
        finally
        {
            IsScanning = false;
        }
    }

    /// <summary>Scans a whole drive or folder and makes it the current tree.</summary>
    public Task StartScanAsync(string path) => RunAsync(path, refreshTarget: null);

    /// <summary>Rescans one folder of the current tree and replaces its contents.</summary>
    public Task RefreshFolderAsync(FsNode folder) => RunAsync(folder.FullPath, folder);

    private async Task RunAsync(string path, FsNode? refreshTarget)
    {
        if (IsScanning) return;

        _scanLabel = refreshTarget is null ? path : $"Refreshing {path}";
        _progress = new ScanProgress();
        _gate = new PauseGate();
        _cts = new CancellationTokenSource();
        IsScanning = true;
        IsPaused = false;
        IsError = false;
        HasStatus = true;
        _elapsed.Restart();
        _timer.Start();
        UpdateLiveStatus();

        try
        {
            // A background cache save may still be reading the tree; never mutate it underneath.
            if (refreshTarget is not null) await _pendingSave;

            var result = await Scanner.ScanAsync(path, new ScanOptions(), _progress, _gate, _cts.Token);
            _elapsed.Stop();
            CurrentPath = "";

            if (refreshTarget is null)
            {
                IsFromCache = false;
                LastResult = result;
                StatusTitle = result.IsComplete
                    ? $"Scan of {result.RootPath} finished"
                    : $"Scan of {result.RootPath} was cancelled. Results are partial";
                StatusDetail = Summary(result);
                ScanFinished?.Invoke(this, result);
                SaveInBackground(result);
                // The previous tree (often millions of nodes) is now garbage; return that memory promptly.
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: true);
            }
            else if (!result.IsComplete)
            {
                StatusTitle = $"Refresh of {path} was cancelled";
                StatusDetail = "The folder's previous contents were kept unchanged.";
            }
            else
            {
                TreeEditor.ReplaceContents(refreshTarget, result.Root);
                StatusTitle = $"Refreshed {path}";
                StatusDetail = Summary(result);
                TreeChanged?.Invoke(this, refreshTarget);
                if (LastResult is { } current) SaveInBackground(current);
            }
        }
        catch (DirectoryNotFoundException) when (refreshTarget?.Parent is { } parent)
        {
            // The folder no longer exists on disk: drop it from the tree.
            TreeEditor.Remove(refreshTarget);
            StatusTitle = $"{path} no longer exists";
            StatusDetail = "It was removed from the results.";
            TreeChanged?.Invoke(this, parent);
            if (LastResult is { } current) SaveInBackground(current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            IsError = true;
            StatusTitle = $"Could not scan {path}";
            StatusDetail = ex.Message;
            CurrentPath = "";
        }
        finally
        {
            _timer.Stop();
            IsScanning = false;
            IsPaused = false;
            _cts.Dispose();
            _cts = null;
            _gate = null;
        }
    }

    /// <summary>
    /// Brings the tree in line with a deletion: items verified gone are removed (sizes above them shrink), folders that
    /// were only partly deleted are rescanned so they show what is really left. Nothing else is assumed.
    /// </summary>
    public async Task ApplyDeletionAsync(DeletionReport report)
    {
        await _pendingSave; // never mutate the tree while the cache writer is reading it
        FsNode? changed = null;
        var refresh = new List<FsNode>();
        foreach (var r in report.Results)
        {
            if (r.Item.Candidate.Tag is not FsNode node) continue;
            if (r.GoneFromDisk)
            {
                var parent = node.Parent;
                if (TreeEditor.Remove(node)) changed ??= parent;
            }
            else if (r.Outcome == DeletionOutcome.PartiallyDeleted && node.IsDirectory)
            {
                refresh.Add(node);
            }
        }

        if (changed is not null)
        {
            TreeChanged?.Invoke(this, changed);
            if (LastResult is { } current) SaveInBackground(current);
        }
        foreach (var folder in refresh) await RefreshFolderAsync(folder);
    }

    private void SaveInBackground(ScanResult result)
    {
        var previous = _pendingSave;
        _pendingSave = Task.Run(async () =>
        {
            await previous;
            try { ScanCache.Save(result); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"Scan cache not saved: {ex.Message}");
            }
        });
    }

    [RelayCommand(CanExecute = nameof(IsScanning))]
    private void TogglePause()
    {
        if (_gate is null) return;
        if (_gate.IsPaused)
        {
            _gate.Resume();
            _elapsed.Start();
            IsPaused = false;
        }
        else
        {
            _gate.Pause();
            _elapsed.Stop();
            IsPaused = true;
        }
        UpdateLiveStatus();
    }

    [RelayCommand(CanExecute = nameof(IsScanning))]
    private void Cancel()
    {
        _gate?.Resume(); // let paused workers observe the cancellation
        _cts?.Cancel();
        StatusTitle = "Cancelling…";
    }

    [RelayCommand]
    private void DismissStatus()
    {
        if (!IsScanning) HasStatus = false;
    }

    private void UpdateLiveStatus()
    {
        if (_progress is null || !IsScanning) return;
        if (_cts?.IsCancellationRequested == true) return;
        StatusTitle = IsPaused ? $"Paused: {_scanLabel}" : $"Scanning {_scanLabel}";
        StatusDetail = $"{_progress.Files:N0} files · {_progress.Folders:N0} folders · " +
                       $"{ByteSize.Format(_progress.BytesOnDisk)} · {FormatDuration(_elapsed.Elapsed)}" +
                       (_progress.Errors > 0 ? $" · {_progress.Errors:N0} unreadable" : "");
        CurrentPath = IsPaused ? "" : _progress.CurrentPath ?? "";
    }

    private static string Summary(ScanResult r) =>
        $"{r.Root.FileCount:N0} files · {r.Root.FolderCount:N0} folders · {ByteSize.Format(r.Root.SizeOnDisk)} on disk · " +
        FormatDuration(r.Duration) + (r.ErrorCount > 0 ? $" · {r.ErrorCount:N0} folders could not be read" : "");

    private static string FormatDuration(TimeSpan t) =>
        t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}:{t.Seconds:00} min" : $"{t.TotalSeconds:0.0} s";

    public static string Ago(DateTime utc)
    {
        var d = DateTime.UtcNow - utc;
        if (d.TotalMinutes < 1) return "just now";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes} min ago";
        if (d.TotalDays < 1) return $"{(int)d.TotalHours} h ago";
        return $"{(int)d.TotalDays} days ago";
    }
}
