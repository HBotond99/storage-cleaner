using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StorageCleaner.App.ViewModels;
using StorageCleaner.Core.Deletion;
using StorageCleaner.Core.Platform;
using StorageCleaner.Core.Util;

namespace StorageCleaner.App.Views;

/// <summary>
/// The single deletion workflow: confirm (what, where, how much, how) → working (progress, cancel) → results
/// (what really happened). Nothing is deleted unless the user presses the primary button in the confirm state.
/// </summary>
public sealed partial class DeleteDialog : ContentDialog
{
    private enum State { Confirm, Working, Results }

    private readonly DeletionPlan _plan;
    private State _state = State.Confirm;
    private CancellationTokenSource? _cts;
    private DeletionReport? _report;
    private List<DeletionItemResult> _results = [];
    private bool _ready; // false while InitializeComponent raises Checked events

    public DeleteDialog(DeletionPlan plan)
    {
        _plan = plan;
        InitializeComponent();
        if (AppServices.Settings.DefaultDeletionMode == DeletionMode.Permanent) PermanentOption.IsChecked = true; // from Settings; still the user's choice
        _ready = true;
        BuildConfirm();
    }

    /// <summary>Plans and runs the deletion of <paramref name="nodes"/> after confirmation. Safe to call from any page.</summary>
    public static Task ShowForAsync(IReadOnlyList<Core.Scanning.FsNode> nodes) =>
        ShowForCandidatesAsync(nodes.Select(Core.Deletion.DeletionCandidate.FromNode).ToList());

    /// <summary>Plans and runs the deletion of prepared candidates (e.g. duplicates with their kept copies) after confirmation.</summary>
    public static async Task ShowForCandidatesAsync(IReadOnlyList<Core.Deletion.DeletionCandidate> candidates)
    {
        if (candidates.Count == 0 || App.MainWindow?.Content?.XamlRoot is not { } root) return;
        if (AppServices.Scan.IsScanning)
        {
            await new ContentDialog
            {
                XamlRoot = root, Title = "A scan is running",
                Content = "Wait for the scan to finish (or cancel it) before deleting, so the results stay accurate.",
                CloseButtonText = "OK", Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
            }.ShowAsync();
            return;
        }
        var plan = await Task.Run(() => DeletionPlan.Create(candidates, AppServices.Safety));
        await new DeleteDialog(plan) { XamlRoot = root }.ShowAsync();
    }

    // ---- Confirm -----------------------------------------------------------------------------

    private void BuildConfirm()
    {
        int n = _plan.Items.Count;
        ItemsList.ItemsSource = _plan.Items.OrderByDescending(i => i.ExpectedBytes).Select(DeletionRowViewModel.ForPlanned).ToList();
        ItemsList.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
        BlockedList.ItemsSource = _plan.Blocked.Select(DeletionRowViewModel.ForBlocked).ToList();
        BlockedBar.IsOpen = _plan.Blocked.Count > 0;
        BlockedBar.Message = _plan.Blocked.Count == 1 ? "This item is protected:" : $"These {_plan.Blocked.Count} items are protected:";
        UnknownSizeBar.IsOpen = _plan.HasUnknownSizes;

        if (n == 0)
        {
            Title = "Nothing can be deleted";
            ConfirmSummary.Text = "Everything selected is in a protected location.";
            RecycleOption.Visibility = PermanentOption.Visibility = AcknowledgeBox.Visibility = Visibility.Collapsed;
            CloseButtonText = "Close";
            return;
        }

        Title = n == 1 ? $"Delete “{System.IO.Path.GetFileName(_plan.Items[0].Path)}”?" : $"Delete {n:N0} items?";
        var folders = _plan.Items.Select(i => System.IO.Path.GetDirectoryName(i.Path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        string where = folders.Count == 1 ? $"from {folders[0]}" : $"from {folders.Count:N0} folders";
        ConfirmSummary.Text = $"{ByteSize.Format(_plan.ExpectedBytes)}{(_plan.HasUnknownSizes ? " or more" : "")} on disk, {where}.";

        AcknowledgeBox.Visibility = _plan.RequiresAcknowledgement ? Visibility.Visible : Visibility.Collapsed;
        AcknowledgeBox.Content = _plan.CautionCount == 1
            ? "I have read the caution above and want to delete this item."
            : $"I have read the cautions above and want to delete these {_plan.CautionCount:N0} items.";
        CloseButtonText = "Cancel";
        UpdateConfirmButtons();
    }

    private DeletionMode Mode => PermanentOption.IsChecked == true ? DeletionMode.Permanent : DeletionMode.RecycleBin;

    private void UpdateConfirmButtons()
    {
        if (!_ready || _state != State.Confirm || _plan.IsEmpty) return;
        PrimaryButtonText = Mode == DeletionMode.Permanent ? "Delete permanently" : "Move to Recycle Bin";
        IsPrimaryButtonEnabled = !_plan.RequiresAcknowledgement || AcknowledgeBox.IsChecked == true;
    }

    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        UpdateConfirmButtons();
    }

    private void Acknowledge_Changed(object sender, RoutedEventArgs e) => UpdateConfirmButtons();

    // ---- Working -----------------------------------------------------------------------------

    private async void Primary_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true; // keep the dialog open through progress and results
        if (_state != State.Confirm) return;
        var mode = Mode;
        bool ack = AcknowledgeBox.IsChecked == true;

        _state = State.Working;
        ConfirmPanel.Visibility = Visibility.Collapsed;
        WorkingPanel.Visibility = Visibility.Visible;
        Title = mode == DeletionMode.Permanent ? "Deleting…" : "Moving to the Recycle Bin…";
        PrimaryButtonText = "";
        CloseButtonText = "Cancel";
        _cts = new CancellationTokenSource();

        var progress = new Progress<DeletionProgress>(p =>
        {
            WorkingTitle.Text = $"Item {p.Index + 1:N0} of {p.Total:N0}";
            WorkingProgress.Value = (double)p.Index / Math.Max(1, p.Total);
            WorkingPath.Text = p.CurrentPath;
        });

        DeletionReport report;
        try
        {
            report = await new DeletionService(AppServices.Safety).ExecuteAsync(_plan, mode, ack, progress, _cts.Token);
        }
        catch (Exception ex)
        {
            ShowError(ex);
            return;
        }

        _report = report;
        _results = [.. report.Results];
        AppServices.Activity.Record(report);
        ShowResults();
        await AppServices.Scan.ApplyDeletionAsync(report);
        AppServices.Dashboard.RefreshDrivesCommand.Execute(null);
        AppServices.RecycleBin.Refresh();
    }

    private void Close_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_state != State.Working) return;
        args.Cancel = true;
        _cts?.Cancel();
        CloseButtonText = "Cancelling…";
    }

    // ---- Results -----------------------------------------------------------------------------

    private void ShowResults()
    {
        var report = _report!;
        _state = State.Results;
        WorkingPanel.Visibility = Visibility.Collapsed;
        ResultsPanel.Visibility = Visibility.Visible;
        CloseButtonText = "Close";

        int total = _results.Count;
        int ok = _results.Count(r => r.Outcome is DeletionOutcome.Deleted or DeletionOutcome.Recycled);
        int pending = _results.Count(r => r.Outcome == DeletionOutcome.PendingReboot);
        long freed = _results.Sum(r => r.BytesFreed);
        long recycled = _results.Sum(r => r.BytesRecycled);
        bool allOk = ok == total;

        Title = allOk ? "Done" : ok == 0 && freed == 0 && pending == 0 ? "Nothing was deleted" : "Finished with problems";
        ResultIcon.Glyph = allOk ? "" : "";
        ResultIcon.Foreground = ThemeBrushes.Get(allOk ? "SystemFillColorSuccessBrush" : "SystemFillColorCautionBrush");

        if (report.Mode == DeletionMode.RecycleBin)
        {
            ResultHeadline.Text = recycled > 0 ? $"Moved {ByteSize.Format(recycled)} to the Recycle Bin" : "Nothing was moved to the Recycle Bin";
            ResultDetail.Text = $"{ok:N0} of {Items(total)} moved. No space is freed until you empty the Recycle Bin; until then they can be restored.";
        }
        else
        {
            ResultHeadline.Text = freed > 0 ? $"Freed {ByteSize.Format(freed)}" : "No space was freed";
            ResultDetail.Text = $"{ok:N0} of {Items(total)} deleted permanently." +
                                (pending > 0 ? $" {pending:N0} will be deleted when Windows restarts; that space is not freed yet." : "");
        }
        if (report.Cancelled) ResultDetail.Text += " The operation was cancelled; remaining items were not touched.";

        DriveText.Text = string.Join("   ", report.DriveChanges.Where(d => d.FreeBefore >= 0 && d.FreeAfter >= 0).Select(d =>
            $"{d.Drive.TrimEnd('\\')} free space: {ByteSize.Format(d.FreeBefore)} → {ByteSize.Format(d.FreeAfter)}" +
            (d.Delta != 0 ? $" ({(d.Delta > 0 ? "+" : "−")}{ByteSize.Format(Math.Abs(d.Delta))}, measured)" : "")));

        var problems = _results.Where(r => r.Outcome is not (DeletionOutcome.Deleted or DeletionOutcome.Recycled)).ToList();
        ProblemsHeader.Text = problems.Count == 0 ? "" : $"{Items(problems.Count)} need{(problems.Count == 1 ? "s" : "")} attention";
        ProblemsHeader.Visibility = ProblemsList.Visibility = problems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ProblemsList.ItemsSource = problems.Select(DeletionRowViewModel.ForResult).ToList();

        var retryable = Retryable().ToList();
        bool needsAdmin = problems.Any(r => r.NeedsAdministrator);
        bool locked = problems.Any(r => r.IsLocked || r.LockingProcesses.Count > 0);
        if (report.Mode == DeletionMode.Permanent && retryable.Count > 0 && ElevationService.IsElevated)
        {
            SecondaryButtonText = "Delete the rest at next restart";
            AdminBar.IsOpen = true;
            AdminBar.Message = "Items that are in use can be deleted when Windows restarts, before programs start. The space is freed only after the restart.";
        }
        else
        {
            SecondaryButtonText = "";
            AdminBar.IsOpen = needsAdmin || locked;
            AdminBar.Message = (locked ? "Close the programs listed above and try again. " : "") +
                               (needsAdmin && !ElevationService.IsElevated
                                   ? "Some items need administrator rights: use “Restart as administrator” on the Dashboard and try again."
                                   : "");
        }
    }

    private static string Items(int n) => n == 1 ? "1 item" : $"{n:N0} items";

    private IEnumerable<DeletionItemResult> Retryable() => _results.Where(r =>
        !r.GoneFromDisk && r.Outcome is DeletionOutcome.Failed or DeletionOutcome.PartiallyDeleted
        && (r.IsLocked || r.NeedsAdministrator || r.LockingProcesses.Count > 0));

    private async void Secondary_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (_state != State.Results || _report is null) return;
        var retry = Retryable().ToList();
        SecondaryButtonText = "";
        var scheduled = await Task.Run(() => new DeletionService(AppServices.Safety).ScheduleForReboot(retry));
        AppServices.Activity.Append(scheduled.Select(r => ActivityLog.FromResult(r, "Delete")));
        foreach (var s in scheduled)
        {
            int i = _results.FindIndex(r => ReferenceEquals(r.Item, s.Item));
            if (i >= 0) _results[i] = s;
        }
        ShowResults();
        SecondaryButtonText = "";
    }

    private void ShowError(Exception ex)
    {
        _state = State.Results;
        WorkingPanel.Visibility = Visibility.Collapsed;
        ResultsPanel.Visibility = Visibility.Visible;
        Title = "The deletion could not run";
        ResultIcon.Glyph = "";
        ResultHeadline.Text = "The operation stopped";
        ResultDetail.Text = ex.Message + " Use “Refresh folder” in the Explorer to see what is on disk now.";
        CloseButtonText = "Close";
        AppServices.Activity.Append([new ActivityEntry
        {
            TimeUtc = DateTime.UtcNow, Operation = "Delete", Path = string.Join("; ", _plan.Items.Take(3).Select(i => i.Path)),
            Outcome = "Error", Message = ex.Message,
        }]);
    }
}
