using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StorageCleaner.Core.Deletion;
using StorageCleaner.Core.Platform;
using StorageCleaner.Core.Scanning;
using StorageCleaner.Core.Util;

namespace StorageCleaner.App.ViewModels;

/// <summary>Settings page. Every change is saved at once; protected folders take effect in the safety policy immediately.</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private bool _loading;

    public SettingsViewModel()
    {
        _loading = true;
        var s = AppServices.Settings;
        PermanentByDefault = s.DefaultDeletionMode == DeletionMode.Permanent;
        LargeItemGb = Math.Round(s.LargeItemBytes / (double)(1L << 30), 2);
        LargeItemPercent = Math.Round(s.LargeItemShare * 100);
        TempMinAgeDays = s.TempMinAgeDays;
        foreach (var f in s.ProtectedFolders) ProtectedFolders.Add(f);
        Status = AppServices.SettingsLoadError ?? "";
        HasStatus = Status.Length > 0;
        _loading = false;
        RefreshCacheInfo();
    }

    public string DataFolder { get; } = Path.GetDirectoryName(Core.Settings.AppSettings.DefaultPath)!;
    public bool IsElevated => ElevationService.IsElevated;
    public bool IsNotElevated => !ElevationService.IsElevated;
    public string ElevationText => ElevationService.IsElevated
        ? "Storage Cleaner is running as administrator: scans include system and other users' folders, and files that stay locked can be deleted at the next restart."
        : "Storage Cleaner is running as a standard user. Some system and other users' folders can't be read, and locked files can't be scheduled for deletion at restart.";

    [ObservableProperty] public partial bool PermanentByDefault { get; set; }
    [ObservableProperty] public partial double LargeItemGb { get; set; }
    [ObservableProperty] public partial double LargeItemPercent { get; set; }
    [ObservableProperty] public partial double TempMinAgeDays { get; set; }
    public ObservableCollection<string> ProtectedFolders { get; } = [];
    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial bool HasStatus { get; set; }
    [ObservableProperty] public partial string SavedScansText { get; set; } = "";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ClearSavedScansCommand))] public partial bool HasOtherScans { get; set; }
    [ObservableProperty] public partial string HashCacheText { get; set; } = "";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ClearHashCacheCommand))] public partial bool HasHashCache { get; set; }

    partial void OnPermanentByDefaultChanged(bool value) => Save();
    partial void OnLargeItemGbChanged(double value) => Save();
    partial void OnLargeItemPercentChanged(double value) => Save();
    partial void OnTempMinAgeDaysChanged(double value) => Save();

    private void Save()
    {
        if (_loading) return;
        var s = AppServices.Settings;
        s.DefaultDeletionMode = PermanentByDefault ? DeletionMode.Permanent : DeletionMode.RecycleBin;
        if (!double.IsNaN(LargeItemGb)) s.LargeItemBytes = (long)(LargeItemGb * (1L << 30));
        if (!double.IsNaN(LargeItemPercent)) s.LargeItemShare = LargeItemPercent / 100;
        if (!double.IsNaN(TempMinAgeDays)) s.TempMinAgeDays = (int)TempMinAgeDays;
        s.ProtectedFolders = [.. ProtectedFolders];
        string? error = AppServices.SaveSettings();
        Status = error ?? "";
        HasStatus = error is not null;
    }

    [RelayCommand]
    private async Task AddProtectedFolderAsync()
    {
        if (App.MainWindow is not { } window) return;
        var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(window.AppWindow.Id);
        var picked = await picker.PickSingleFolderAsync();
        if (picked is null) return;
        string path = PathUtil.Normalize(picked.Path);
        if (ProtectedFolders.Any(f => string.Equals(f, path, StringComparison.OrdinalIgnoreCase))) return;
        ProtectedFolders.Add(path);
        Save();
    }

    [RelayCommand]
    private void RemoveProtectedFolder(string? path)
    {
        if (path is null) return;
        ProtectedFolders.Remove(path);
        Save();
    }

    // ---- Cache management (Storage Cleaner's own files only) --------------------------------

    private static string? CurrentScanFile() =>
        AppServices.Scan.LastResult is { } r ? ScanCache.FileFor(r.RootPath) : null;

    private static List<FileInfo> OtherScanFiles()
    {
        var dir = new DirectoryInfo(ScanCache.DefaultDirectory);
        if (!dir.Exists) return [];
        string? current = CurrentScanFile();
        return dir.EnumerateFiles("*.scan").Where(f => !string.Equals(f.FullName, current, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public void RefreshCacheInfo()
    {
        try
        {
            var others = OtherScanFiles();
            string? current = CurrentScanFile();
            long currentSize = current is not null && File.Exists(current) ? new FileInfo(current).Length : 0;
            SavedScansText = (currentSize > 0 ? $"The current scan's saved copy: {ByteSize.Format(currentSize)}. " : "")
                + (others.Count == 0 ? "No other saved scans." : $"{others.Count:N0} other saved scan{(others.Count == 1 ? "" : "s")}: {ByteSize.Format(others.Sum(f => f.Length))}.");
            HasOtherScans = others.Count > 0;
            var hashes = new FileInfo(Core.Duplicates.HashCache.DefaultPath);
            HashCacheText = hashes.Exists
                ? $"{AppServices.Hashes.Count:N0} remembered file hashes, {ByteSize.Format(hashes.Length)}. They make repeated duplicate searches fast."
                : "No remembered file hashes.";
            HasHashCache = hashes.Exists || AppServices.Hashes.Count > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SavedScansText = $"The cache folder could not be read: {ex.Message}";
        }
    }

    private static async Task<bool> ConfirmAsync(string title, string text, string button)
    {
        if (App.MainWindow?.Content?.XamlRoot is not { } root) return false;
        var dialog = new ContentDialog
        {
            XamlRoot = root, Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
            Title = title, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = button, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    [RelayCommand(CanExecute = nameof(HasOtherScans))]
    private async Task ClearSavedScansAsync()
    {
        var files = OtherScanFiles();
        if (files.Count == 0) return;
        if (!await ConfirmAsync("Delete saved scans?",
                $"Deletes {files.Count:N0} saved scan result{(files.Count == 1 ? "" : "s")} ({ByteSize.Format(files.Sum(f => f.Length))}) from Storage Cleaner's cache folder. " +
                "The current scan is kept. Your own files are not affected; a deleted result just needs a new scan.", "Delete saved scans")) return;
        var failed = new List<string>();
        foreach (var f in files)
        {
            try { f.Delete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed.Add($"{f.Name}: {ex.Message}"); }
        }
        RefreshCacheInfo();
        Status = failed.Count == 0 ? $"Deleted {files.Count:N0} saved scan(s)." : $"{failed.Count:N0} saved scan(s) could not be deleted: {string.Join("; ", failed)}";
        HasStatus = true;
    }

    [RelayCommand(CanExecute = nameof(HasHashCache))]
    private async Task ClearHashCacheAsync()
    {
        if (AppServices.DuplicatesIfCreated is { IsSearching: true })
        {
            Status = "Wait for the duplicate search to finish before clearing remembered hashes.";
            HasStatus = true;
            return;
        }
        if (!await ConfirmAsync("Forget remembered hashes?",
                "Storage Cleaner forgets the file hashes it remembered from duplicate searches. Your files are not affected; the next search reads the files again.",
                "Forget hashes")) return;
        try
        {
            AppServices.Hashes.Clear();
            Status = "Remembered hashes cleared.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"The hash cache could not be deleted: {ex.Message}";
        }
        HasStatus = true;
        RefreshCacheInfo();
    }

    [RelayCommand]
    private void OpenDataFolder()
    {
        Directory.CreateDirectory(DataFolder);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{DataFolder}\"") { UseShellExecute = true });
    }

    [RelayCommand]
    private void RestartElevated()
    {
        if (ElevationService.TryRestartElevated())
            App.MainWindow?.Close();
        else
        {
            Status = "Windows did not allow the restart as administrator (the prompt was declined). Storage Cleaner keeps running as before.";
            HasStatus = true;
        }
    }
}
