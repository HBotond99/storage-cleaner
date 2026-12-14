using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StorageCleaner.Core.Apps;
using StorageCleaner.Core.Deletion;
using StorageCleaner.Core.Util;

namespace StorageCleaner.App.Views;

/// <summary>
/// Uninstall workflow for one app: confirm (what, how, warnings) → waiting (the app's own uninstaller runs; the user can
/// stop waiting, which never kills it) → result (verified outcome, measured space, left-over folder). Nothing runs
/// unless the user presses Uninstall.
/// </summary>
public sealed partial class UninstallDialog : ContentDialog
{
    private enum State { Confirm, Working, Results }

    private readonly InstalledApp _app;
    private State _state = State.Confirm;
    private CancellationTokenSource? _stopWaiting;
    private readonly StackPanel _body = new() { Spacing = 10, MinWidth = 460, MaxWidth = 560 };
    private readonly CheckBox _ack = new();

    public UninstallDialog(InstalledApp app)
    {
        _app = app;
        Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"];
        Content = new ScrollViewer { Content = _body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        PrimaryButtonClick += Primary_Click;
        CloseButtonClick += Close_Click;
        BuildConfirm();
    }

    public static async Task ShowForAsync(InstalledApp app)
    {
        if (App.MainWindow?.Content?.XamlRoot is not { } root) return;
        await new UninstallDialog(app) { XamlRoot = root }.ShowAsync();
    }

    private static TextBlock Text(string s, bool secondary = false, bool strong = false)
    {
        var t = new TextBlock { Text = s, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        if (secondary) t.Style = (Style)Application.Current.Resources["SecondaryTextStyle"];
        if (strong) t.Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"];
        return t;
    }

    private void BuildConfirm()
    {
        Title = $"Uninstall “{_app.Name}”?";
        _body.Children.Clear();
        var facts = new List<string>();
        if (_app.Publisher.Length > 0) facts.Add(_app.Publisher);
        if (_app.Version.Length > 0) facts.Add($"version {_app.Version}");
        if (_app.Size > 0) facts.Add($"{ByteSize.Format(_app.Size)} ({(_app.SizeSource == SizeSource.Measured ? "measured" : "reported by the publisher")})");
        _body.Children.Add(Text(string.Join(" · ", facts), secondary: true));
        if (_app.InstallLocation is { } loc) _body.Children.Add(Text($"Installed in {loc}", secondary: true));
        _body.Children.Add(Text(_app.MechanismDescription));
        _body.Children.Add(Text(_app.Kind == AppKind.Store
            ? "Storage Cleaner checks afterwards that the package is really gone and measures the space on the drive."
            : "Follow the uninstaller's own steps if it asks anything. Storage Cleaner then checks that the app is really gone and measures the space on the drive. Its folder is never deleted directly.",
            secondary: true));

        if (_app.Warning is { } warning)
        {
            _body.Children.Add(new InfoBar { Severity = InfoBarSeverity.Warning, IsOpen = true, IsClosable = false, Message = warning });
            _ack.Content = "I understand and want to uninstall it.";
            _ack.Checked += (_, _) => IsPrimaryButtonEnabled = true;
            _ack.Unchecked += (_, _) => IsPrimaryButtonEnabled = false;
            _body.Children.Add(_ack);
        }

        if (_app.CannotUninstallReason is { } reason)
        {
            Title = $"“{_app.Name}” can't be uninstalled here";
            _body.Children.Add(new InfoBar { Severity = InfoBarSeverity.Informational, IsOpen = true, IsClosable = false, Message = reason });
            PrimaryButtonText = "";
            CloseButtonText = "Close";
            return;
        }
        PrimaryButtonText = "Uninstall";
        CloseButtonText = "Cancel";
        DefaultButton = ContentDialogButton.Close;
        IsPrimaryButtonEnabled = _app.Warning is null;
    }

    private async void Primary_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true; // keep the dialog open through the wait and the result
        if (_state != State.Confirm || !_app.CanUninstall) return;
        _state = State.Working;
        Title = $"Uninstalling “{_app.Name}”…";
        PrimaryButtonText = "";
        CloseButtonText = "Stop waiting";
        _body.Children.Clear();
        var status = Text("Starting the uninstaller…");
        _body.Children.Add(new ProgressBar { IsIndeterminate = true });
        _body.Children.Add(status);
        _body.Children.Add(Text("“Stop waiting” only stops Storage Cleaner from waiting; it never stops the uninstaller.", secondary: true));
        _stopWaiting = new CancellationTokenSource();
        var progress = new Progress<string>(s => status.Text = s);

        UninstallResult result;
        try
        {
            result = await new UninstallService().UninstallAsync(_app, progress, _stopWaiting.Token);
        }
        catch (Exception ex)
        {
            result = new UninstallResult { App = _app, Outcome = UninstallOutcome.Failed, Message = $"Unexpected error: {ex.Message}" };
        }
        Record(result);
        ShowResult(result);
        AppServices.Dashboard.RefreshDrivesCommand.Execute(null);
    }

    private static void Record(UninstallResult r)
    {
        string where = r.App.InstallLocation ?? r.App.PackageFullName ?? r.App.Registry?.ToString() ?? "";
        string space = r.Space is { } s ? $" Free space on {s.Drive}: {ByteSize.Format(s.FreeBefore)} → {ByteSize.Format(s.FreeAfter)} (measured)." : "";
        AppServices.Activity.Append([new ActivityEntry
        {
            TimeUtc = DateTime.UtcNow,
            Operation = "Uninstall",
            Path = string.IsNullOrEmpty(where) ? r.App.Name : $"{r.App.Name} ({where})",
            Outcome = r.Outcome.ToString(),
            BytesFreed = r.BytesFreed,
            Message = r.Message + space + (r.LeftoverFolder is { } l ? $" Its folder is still there: {l}" : ""),
        }]);
    }

    private void ShowResult(UninstallResult r)
    {
        _state = State.Results;
        Title = r.Outcome switch
        {
            UninstallOutcome.Uninstalled => "Uninstalled",
            UninstallOutcome.UninstalledRestartNeeded => "Uninstalled. Restart needed",
            UninstallOutcome.Cancelled => "Cancelled",
            UninstallOutcome.NotInstalled => "Already gone",
            UninstallOutcome.StoppedWaiting => "Stopped waiting",
            UninstallOutcome.StillInstalled => "Still installed",
            _ => "Not uninstalled",
        };
        _body.Children.Clear();
        _body.Children.Add(new InfoBar
        {
            Severity = r.Succeeded ? InfoBarSeverity.Success : r.Outcome is UninstallOutcome.Cancelled or UninstallOutcome.NotInstalled
                ? InfoBarSeverity.Informational : InfoBarSeverity.Warning,
            IsOpen = true, IsClosable = false, Title = _app.Name, Message = r.Message,
        });
        if (r.Succeeded && r.Space is { } s)
        {
            string delta = s.Delta >= 0 ? $"+{ByteSize.Format(s.Delta)}" : $"−{ByteSize.Format(-s.Delta)}";
            _body.Children.Add(Text($"{s.Drive.TrimEnd('\\')} free space: {ByteSize.Format(s.FreeBefore)} → {ByteSize.Format(s.FreeAfter)} ({delta}, measured)", strong: true));
            _body.Children.Add(Text("Measured on the drive, so other programs writing or deleting files at the same time affect it too.", secondary: true));
        }
        else if (!r.Succeeded)
        {
            _body.Children.Add(Text("No space is reported as freed, because the app is not verified as uninstalled.", secondary: true));
        }
        if (r.LeftoverFolder is { } folder)
        {
            _body.Children.Add(Text($"Its folder is still there: {folder}. It may hold settings or files you made. You can review it in the Explorer page and delete it there if you no longer need it."));
            var open = new HyperlinkButton { Content = "Show in File Explorer" };
            open.Click += (_, _) => Core.Platform.ElevationService.RevealInExplorer(folder);
            _body.Children.Add(open);
        }
        PrimaryButtonText = "";
        CloseButtonText = "Close";
    }

    private void Close_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_state != State.Working) return;
        args.Cancel = true; // the result follows once the service notices
        CloseButtonText = "Stopping…";
        _stopWaiting?.Cancel();
    }
}
