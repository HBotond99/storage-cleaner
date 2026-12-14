using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using StorageCleaner.Core.Apps;
using StorageCleaner.Core.Platform;
using StorageCleaner.Core.Util;

namespace StorageCleaner.App.ViewModels;

public sealed record SortChoice(string Label, string Key)
{
    public override string ToString() => Label;
}

/// <summary>The Apps page: installed desktop and Store apps, largest first, each uninstalled only through Windows' own mechanism.</summary>
public sealed partial class AppsViewModel : ObservableObject
{
    private readonly DispatcherQueue _dispatcher;
    private readonly AppCatalog _catalog = new(AppServices.Safety);
    private List<AppRowViewModel> _all = [];
    private bool _measured;
    private CancellationTokenSource? _measureCts;

    public AppsViewModel(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        Sorts = [new("Size", "size"), new("Name", "name"), new("Install date", "date"), new("Publisher", "publisher")];
        SelectedSort = Sorts[0];
    }

    public IReadOnlyList<SortChoice> Sorts { get; }
    /// <summary>Every listed app, including hidden Windows components (for the Dashboard).</summary>
    public IReadOnlyList<AppRowViewModel> AllRows => _all;
    [ObservableProperty] public partial SortChoice SelectedSort { get; set; }
    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial bool ShowComponents { get; set; }
    [ObservableProperty] public partial List<AppRowViewModel> Rows { get; set; } = [];
    [ObservableProperty] public partial string Summary { get; set; } = "";
    [ObservableProperty] public partial string Notice { get; set; } = "";
    [ObservableProperty] public partial bool HasNotice { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NotLoading))] public partial bool IsLoading { get; set; }
    public bool NotLoading => !IsLoading;
    [ObservableProperty] public partial bool IsMeasuring { get; set; }

    partial void OnSelectedSortChanged(SortChoice value) => ApplyFilter();
    partial void OnSearchTextChanged(string value) => ApplyFilter();
    partial void OnShowComponentsChanged(bool value) => ApplyFilter();

    /// <summary>Lists apps (fast). With <paramref name="measure"/>, also measures install folders and loads icons.</summary>
    public async Task LoadAsync(bool measure)
    {
        if (IsLoading) return;
        IsLoading = true;
        _measureCts?.Cancel();
        try
        {
            var (apps, storeError) = await Task.Run(() => _catalog.Load());
            AppServices.Safety.SetApplicationRoots(_catalog.ApplicationRoots(apps));
            _all = apps.Select(a => new AppRowViewModel(a)).ToList();
            Notice = storeError ?? "";
            HasNotice = storeError is not null;
            _measured = false;
            ApplyFilter();
        }
        catch (Exception ex)
        {
            Notice = $"Installed apps could not be listed: {ex.Message}";
            HasNotice = true;
        }
        finally { IsLoading = false; }
        if (measure) await MeasureAndDecorateAsync();
    }

    /// <summary>Called when the page is shown: loads (once) and measures (once per list).</summary>
    public async Task EnsureLoadedAsync()
    {
        if (_all.Count == 0) await LoadAsync(measure: true);
        else if (!_measured) await MeasureAndDecorateAsync();
    }

    [RelayCommand]
    private Task Reload() => LoadAsync(measure: true);

    private async Task MeasureAndDecorateAsync()
    {
        _measured = true;
        var rows = _all;
        var cts = _measureCts = new CancellationTokenSource();
        IsMeasuring = true;
        foreach (var r in rows) r.SetMeasuring(r.App.InstallLocation is not null && r.App.Class != AppClass.WindowsComponent);
        var icons = LoadIconsAsync(rows, cts.Token);
        var scanRoot = AppServices.Scan.LastResult?.Root;
        await Task.Run(() => _catalog.Measure(rows.Select(r => r.App).ToList(), scanRoot,
            app => _dispatcher.TryEnqueue(() => rows.FirstOrDefault(r => ReferenceEquals(r.App, app))?.Refresh()), cts.Token));
        foreach (var r in rows) r.SetMeasuring(false);
        IsMeasuring = false;
        ApplyFilter();
        await icons;
    }

    private static async Task LoadIconsAsync(List<AppRowViewModel> rows, CancellationToken ct)
    {
        foreach (var r in rows.OrderByDescending(r => r.App.Size))
        {
            if (ct.IsCancellationRequested) return;
            if (r.App.Class == AppClass.WindowsComponent) continue;
            r.Icon = await AppIcons.LoadAsync(r.App);
        }
    }

    private void ApplyFilter()
    {
        IEnumerable<AppRowViewModel> q = _all;
        if (!ShowComponents) q = q.Where(r => r.App.Class != AppClass.WindowsComponent);
        var s = SearchText.Trim();
        if (s.Length > 0)
            q = q.Where(r => r.App.Name.Contains(s, StringComparison.CurrentCultureIgnoreCase)
                          || r.App.Publisher.Contains(s, StringComparison.CurrentCultureIgnoreCase));
        q = SelectedSort.Key switch
        {
            "name" => q.OrderBy(r => r.App.Name, StringComparer.CurrentCultureIgnoreCase),
            "date" => q.OrderByDescending(r => r.App.InstallDate ?? DateTime.MinValue),
            "publisher" => q.OrderBy(r => r.App.Publisher, StringComparer.CurrentCultureIgnoreCase).ThenBy(r => r.App.Name),
            _ => q.OrderByDescending(r => r.App.Size).ThenBy(r => r.App.Name, StringComparer.CurrentCultureIgnoreCase),
        };
        Rows = q.ToList();

        var visible = _all.Where(r => r.App.Class != AppClass.WindowsComponent).ToList();
        int components = _all.Count - visible.Count;
        long measured = visible.Where(r => r.App.MeasuredSize is not null).Sum(r => r.App.MeasuredSize!.Value);
        Summary = $"{visible.Count:N0} apps ({visible.Count(r => r.App.Kind == AppKind.Store):N0} from the Store)"
                  + (measured > 0 ? $" · {ByteSize.Format(measured)} in measured install folders" : "")
                  + $" · {components:N0} Windows components {(ShowComponents ? "shown" : "hidden")}"
                  + (Rows.Count != (ShowComponents ? _all.Count : visible.Count) ? $" · {Rows.Count:N0} match the search" : "");
    }

    [RelayCommand]
    private async Task UninstallAsync(AppRowViewModel? row)
    {
        if (row is null) return;
        await Views.UninstallDialog.ShowForAsync(row.App);
        await LoadAsync(measure: true);
    }
}

public sealed partial class AppRowViewModel : ObservableObject
{
    private bool _measuring;

    public AppRowViewModel(InstalledApp app) => App = app;

    public InstalledApp App { get; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasIcon), nameof(NoIcon))] public partial ImageSource? Icon { get; set; }
    public bool HasIcon => Icon is not null;
    public bool NoIcon => Icon is null;

    public string Name => App.Name;
    public string Details => string.Join(" · ", new[] { App.Publisher, App.Version.Length > 0 ? $"version {App.Version}" : "" }.Where(s => s.Length > 0));
    public string Badge => App.Class switch
    {
        AppClass.WindowsComponent => "Windows component",
        AppClass.Driver => "Driver",
        AppClass.SharedRuntime => "Shared runtime",
        _ => App.Kind == AppKind.Store ? "Store app" : "Desktop app",
    };
    public string Location => App.InstallLocation ?? (App.Kind == AppKind.Store ? "" : "No install folder registered");
    public bool HasLocation => App.InstallLocation is not null;
    public string InstalledText => App.InstallDate is { } d ? $"Installed {d:d}" : "";
    public string SizeText => _measuring && App.MeasuredSize is null ? "Measuring…"
        : App.Size > 0 ? ByteSize.Format(App.Size) : "Unknown size";
    public string SizeSourceText => App.SizeSource switch
    {
        SizeSource.Measured => "measured",
        SizeSource.Reported => _measuring ? "" : "reported by publisher",
        _ => "",
    };
    public string SizeTooltip => App.MeasureNote ?? (App.SizeSource == SizeSource.Reported
        ? "The size the publisher registered. It is often inaccurate; the install folder could not be measured."
        : App.SizeSource == SizeSource.Measured ? "Size on disk of the install folder." : "No size is known.");
    public bool CanUninstall => App.CanUninstall;
    public string UninstallTooltip => App.CannotUninstallReason ?? App.MechanismDescription;
    public string UninstallName => $"Uninstall {App.Name}";
    public string? Warning => App.Warning;
    public bool HasWarning => App.Warning is not null;

    internal void SetMeasuring(bool on)
    {
        _measuring = on;
        Refresh();
    }

    internal void Refresh()
    {
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(SizeSourceText));
        OnPropertyChanged(nameof(SizeTooltip));
    }

    [RelayCommand]
    private void OpenFolder()
    {
        if (App.InstallLocation is { } l) ElevationService.RevealInExplorer(l);
    }
}

/// <summary>Loads app icons: the package logo for Store apps, the registered icon (or its file's icon) for desktop apps.</summary>
internal static class AppIcons
{
    public static async Task<ImageSource?> LoadAsync(InstalledApp app)
    {
        try
        {
            Windows.Storage.Streams.IRandomAccessStream? stream = null;
            if (app.Kind == AppKind.Store && app.PackageFullName is { } full)
            {
                var pkg = new Windows.Management.Deployment.PackageManager().FindPackageForUser(string.Empty, full);
                if (pkg is null) return null;
                stream = await pkg.GetLogoAsRandomAccessStreamReference(new Windows.Foundation.Size(32, 32)).OpenReadAsync();
            }
            else if (app.IconPath is { } path && File.Exists(path))
            {
                var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
                stream = Path.GetExtension(path).Equals(".ico", StringComparison.OrdinalIgnoreCase)
                    ? await file.OpenReadAsync()
                    : await file.GetThumbnailAsync(Windows.Storage.FileProperties.ThumbnailMode.SingleItem, 32,
                        Windows.Storage.FileProperties.ThumbnailOptions.ResizeThumbnail);
            }
            if (stream is null) return null;
            var bmp = new BitmapImage { DecodePixelWidth = 32 };
            await bmp.SetSourceAsync(stream);
            return bmp;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }
}
