using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Retromind.Resources;
using Retromind.Services.LocalArchive;
using Retromind.Services.LocalInstall;
using static Retromind.Services.LocalInstall.LocalInstallText;

namespace Retromind.ViewModels;

internal sealed partial class LocalAdditionalPackagePickerViewModel : ViewModelBase, IDisposable
{
    internal sealed class Row(LocalArchivePackageKey key, LocalArchivePackage package, string title, bool damaged, bool preferred) : ObservableObject
    {
        internal LocalArchivePackageKey Key { get; } = key;
        internal LocalArchivePackage Package { get; } = package;
        internal bool Damaged { get; } = damaged;
        internal bool Preferred { get; } = preferred;
        public string Title { get; } = title;
        public string Name => Package.Name;
        public string Type => LocalArchiveStrings.Get(Package.Type.ToString());
        public string Version => Package.Version ?? GameArchiveStrings.Get("Unknown", "Unknown");
        public string Platform => Package.Platform.ToString();
        private string _status = LocalArchiveStrings.Get(damaged ? "Changed" : "Pending");
        public string Status { get => _status; internal set => SetProperty(ref _status, value); }
    }

    private readonly LocalArchiveStore _store;
    private readonly LocalArchiveCatalog _catalog;
    private readonly Row[] _all;
    private CancellationTokenSource? _checking;
    private bool _disposed;

    [ObservableProperty] private string _search = "";
    [ObservableProperty] private bool _allPackages;
    [ObservableProperty] private IReadOnlyList<Row> _rows = [];
    [ObservableProperty] private Row? _selected;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _ready;

    internal LocalAdditionalPackagePickerViewModel(LocalArchiveStore store, LocalArchiveCatalog catalog,
        string title, LocalInstallPlatform platform, Guid? preferred, IReadOnlySet<LocalArchiveGameKey>? preferredLinks = null)
    {
        _store = store;
        _catalog = catalog;
        Title = string.Format(Get("AdditionalFor", "Additional software for {0}"), title);
        _all = catalog.Manifest.Products.SelectMany(product => product.Packages
                .Where(package => package.Type != LocalArchivePackageType.MainGame && package.Platform == platform)
                .Select(package => new Row(new(catalog.Manifest.Archive, product.Id, package.Id), package, product.Title,
                    LocalArchiveStore.Members(package).Any(path => catalog.Index.Files[path].Damaged),
                    package.GameLink is { IsValid: true } link ? preferredLinks?.Contains(link.Key) == true :
                        package.GameLink == null && product.Id == preferred)))
            .OrderBy(row => !row.Preferred).ThenBy(row => row.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        _allPackages = !_all.Any(row => row.Preferred);
        Filter();
    }

    public string Title { get; }
    public string AllLabel => Get("AdditionalAll", "Show all local additional packages");
    public string SearchLabel => Get("AdditionalSearch", "Find game or package");
    public string InstallLabel => Get("Install", "Install");
    public string EmptyLabel => Get("AdditionalNoPackages", "No suitable packages.");
    public bool IsEmpty => Rows.Count == 0;
    public string CancelLabel => Strings.Button_Cancel;

    partial void OnSearchChanged(string value) => Filter();
    partial void OnAllPackagesChanged(bool value) => Filter();
    partial void OnSelectedChanged(Row? value) => _ = StockAsync(value);

    private void Filter()
    {
        var search = Search.Trim();
        var previous = Selected;
        Rows = _all.Where(row => (AllPackages || row.Preferred) &&
            (row.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
                row.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase))).ToArray();
        Selected = Rows.Contains(previous) ? previous : Rows.FirstOrDefault();
        OnPropertyChanged(nameof(IsEmpty));
    }

    private async Task StockAsync(Row? row)
    {
        _checking?.Cancel();
        Ready = false;
        Status = row?.Status ?? "";
        if (_disposed || row == null) return;
        using var check = new CancellationTokenSource();
        _checking = check;
        try
        {
            var stock = await _store.CheckStockAsync(_catalog, row.Package, check.Token);
            if (_disposed || check.IsCancellationRequested || Selected != row) return;
            var states = stock.Files.Values;
            var blocked = states.FirstOrDefault(state => state is LocalArchiveFileState.Missing or
                LocalArchiveFileState.Unavailable or LocalArchiveFileState.Changed);
            Ready = blocked == LocalArchiveFileState.Pending && !row.Damaged;
            Status = LocalArchiveStrings.Get(blocked == LocalArchiveFileState.Unavailable ? "UnavailablePart" :
                blocked != LocalArchiveFileState.Pending ? blocked.ToString() : row.Damaged ? "Changed" :
                states.All(state => state == LocalArchiveFileState.Confirmed) ? "Confirmed" : "Stale");
            row.Status = Status;
        }
        catch (OperationCanceledException) when (check.IsCancellationRequested) { }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (!_disposed && Selected == row && !check.IsCancellationRequested)
                Status = ex is LocalArchiveException local ? LocalArchiveStrings.Message(local) : LocalArchiveStrings.Get("Unavailable");
        }
        finally { if (ReferenceEquals(_checking, check)) _checking = null; }
    }

    public void Dispose()
    {
        _disposed = true;
        _checking?.Cancel();
    }
}
