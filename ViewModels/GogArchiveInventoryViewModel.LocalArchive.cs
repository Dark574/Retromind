using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Retromind.Resources;
using Retromind.Services.LocalArchive;
using Retromind.Services.Stores;
using static Retromind.Resources.LocalArchiveStrings;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private Func<LocalArchiveStore>? _localStore;
    private LocalArchiveCatalog? _localCatalog;
    private LocalArchiveStock? _localStock;
    private LocalArchivePackageRow? _selectedLocalPackage;
    private bool _localConnected, _localLoading, _localBusy;
    private string? _localError, _localCheckText;
    private double _localCheckProgress;
    private CancellationTokenSource? _localRead;
    private Dictionary<Guid, LocalArchiveProductRow> _localProducts =
        new Dictionary<Guid, LocalArchiveProductRow>();
    private LocalArchiveProductRow[] _orderedLocalProducts = [];
    private string[] _localLanguages = [];
    private readonly DispatcherTimer _localConnectionTimer = new() { Interval = TimeSpan.FromSeconds(4) };

    public bool ShowLocalDetails => SelectedGameArchiveRow?.Key.Source == GameArchiveSource.Local;
    public bool LocalArchiveConnected => _localConnected;
    public bool HasLocalConnection => _localStore != null;
    public string LocalConnection => GameArchiveStrings.Get("Local", "Local") + " · " +
        (_localLoading ? GameArchiveStrings.Get("Loading", "Loading…") : _localError ??
            (_localConnected ? SharedArchivePath != null ? _localCatalog?.Manifest.Products.Length == 0
                ? GameArchiveStrings.Get("Configuration.Empty", "No packages registered")
                : GameArchiveStrings.Get("Configuration.AvailableShort", "Available") : _localStore?.Invoke().ArchiveFolder : Get("NotRegistered")));
    public string LocalConnectionDetails => string.Join(Environment.NewLine, LocalConnection, _localStore?.Invoke().ArchiveFolder);
    public string? LocalCheckText { get => _localCheckText; private set => SetProperty(ref _localCheckText, value); }
    public double LocalCheckProgress { get => _localCheckProgress; private set => SetProperty(ref _localCheckProgress, value); }
    public IReadOnlyList<LocalArchivePackageRow> SelectedLocalPackages => SelectedGameArchiveRow?.LocalPackages ?? [];
    public string SelectedLocalSize => SelectedGameArchiveRow?.LocalProduct?.Size ?? "";
    public string? SelectedLocalDetails => SelectedLocalPackage?.TechnicalDetails;
    public bool ShowLocalInstall => SelectedLocalPackage?.IsMainGame == true;
    public bool ShowLocalAdditional => SelectedLocalPackage is { IsMainGame: false };
    public string LocalAdditionalLabel => Retromind.Services.LocalInstall.LocalInstallText.Get("AdditionalMenu", "Install additional software…");

    public LocalArchivePackageRow? SelectedLocalPackage
    {
        get => _selectedLocalPackage;
        set
        {
            if (value != null && !SelectedLocalPackages.Contains(value)) return;
            if (!SetProperty(ref _selectedLocalPackage, value)) return;
            OnPropertyChanged(nameof(ShowLocalInstall));
            OnPropertyChanged(nameof(ShowLocalAdditional));
            OnPropertyChanged(nameof(SelectedLocalDetails));
            RefreshGameLinkPresentation();
            RefreshLocalCommands();
        }
    }

    public IAsyncRelayCommand? VerifyLocalPackage { get; private set; }
    public IAsyncRelayCommand? EditLocalPackage { get; private set; }
    public IAsyncRelayCommand? InstallLocalPackage { get; private set; }
    public IAsyncRelayCommand? InstallLocalAdditional { get; private set; }
    public IAsyncRelayCommand? OpenLocalPackageFolder { get; private set; }
    public IRelayCommand? CancelLocalVerification { get; private set; }
    private bool CanActOnLocalPackage => _localConnected && !_localLoading && !_localBusy &&
        !IsTargetLocked && _localCatalog?.Manifest.Removal == null && SelectedLocalPackage != null;

    internal void ConfigureLocalArchive(Func<LocalArchiveStore> store,
        Func<LocalArchiveCatalog, LocalArchivePackageEdit, Task<LocalArchiveEditResult?>> edit,
        Func<LocalArchiveStore, LocalArchivePackageKey, Task>? install, Func<string, Task> displayError,
        Func<LocalArchiveStore, LocalArchivePackageKey, Task>? additional = null)
    {
        _localStore = store;
        EditLocalPackage = new AsyncRelayCommand(() => UsePackage(async (_, row, _) =>
        {
            if (_localCatalog is not { } catalog || !catalog.Index.Products.TryGetValue(row.Key.Product, out var product) ||
                product.Packages.FirstOrDefault(package => package.Id == row.Key.Package) is not { } package) return;
            var result = await edit(catalog, new(row.Key, product, package, product.Id, product.Title, package.Name,
                package.Type, package.Version, package.Language));
            if (result != null && !_disposed)
            {
                var old = row.Key.Product;
                _localCatalog = result.Catalog;
                if (_localStock != null && result.Catalog.Index.Products[result.Product].Packages.FirstOrDefault(package => package.Id == row.Key.Package) is { } updated)
                {
                    var current = await _localStore!().CheckStockAsync(result.Catalog, updated);
                    var states = _localStock.Files.Where(pair => result.Catalog.Index.Files.ContainsKey(pair.Key)).ToDictionary(StringComparer.Ordinal);
                    foreach (var (path, state) in current.Files) states[path] = state;
                    _localStock = new(states);
                }
                UpdateLocalProducts(old, result.Product);
                RebuildGameArchiveRows(new(GameArchiveSource.Local, result.Product.ToString("N")), row.Key.Package);
            }
        }), () => CanActOnLocalPackage);
        InstallLocalPackage = new AsyncRelayCommand(() => UsePackage((archive, row, _) =>
            install?.Invoke(archive, row.Key) ?? Task.CompletedTask),
            () => CanActOnLocalPackage && ShowLocalInstall && install != null &&
                SelectedLocalPackage?.CanInstall == true);
        InstallLocalAdditional = new AsyncRelayCommand(() => UsePackage((archive, row, _) =>
            additional?.Invoke(archive, row.Key) ?? Task.CompletedTask),
            () => CanActOnLocalPackage && ShowLocalAdditional && additional != null &&
                SelectedLocalPackage?.CanInstall == true);
        OpenLocalPackageFolder = new AsyncRelayCommand(ct => UsePackage(async (archive, row, _) =>
        {
            var path = await archive.PackageFolderAsync(row.Key, ct);
            if (_openFolder == null || !await _openFolder(path, ct))
                await displayError(Get("FolderUnavailable"));
        }), () => CanActOnLocalPackage);
        VerifyLocalPackage = new AsyncRelayCommand(ct => UsePackage(async (archive, row, _) =>
        {
            var package = row.Name + " · " + row.Version;
            LocalCheckText = package + Environment.NewLine + Get("Checking");
            LocalCheckProgress = 0;
            var progress = new Progress<LocalArchiveProgress>(state =>
            {
                if (ct.IsCancellationRequested || VerifyLocalPackage?.IsRunning != true) return;
                LocalCheckProgress = state.Total == 0 ? 0 : Math.Min(100, 100d * state.Processed / state.Total);
                LocalCheckText = package + Environment.NewLine + string.Format(Get("CheckingFile"), Path.GetFileName(state.File),
                    StoreDiskSpaceHelper.FormatByteSize(state.Processed), StoreDiskSpaceHelper.FormatByteSize(state.Total));
            });
            var checkedPackage = await archive.VerifyAsync(row.Key, progress, ct);
            if (_disposed) return;
            _localCatalog = checkedPackage.Catalog;
            var states = _localStock?.Files.ToDictionary(StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
            foreach (var (path, state) in checkedPackage.Stock.Files) states[path] = state;
            _localStock = new(states);
            UpdateLocalProducts(_localProducts.Values.Where(product => product.Product.Packages.Any(package =>
                LocalArchiveStore.Members(package).Any(checkedPackage.Stock.Files.ContainsKey))).Select(product => product.Product.Id).ToArray());
            RebuildGameArchiveRows();
            LocalCheckText = package + Environment.NewLine +
                (checkedPackage.Stock.Files.Values.All(state => state == LocalArchiveFileState.Confirmed)
                    ? Get("Confirmed") : Get("CheckFindings"));
        }), () => CanActOnLocalPackage);
        CancelLocalVerification = new RelayCommand(VerifyLocalPackage.Cancel, () => VerifyLocalPackage.CanBeCanceled);
        VerifyLocalPackage.PropertyChanged += (_, _) => CancelLocalVerification.NotifyCanExecuteChanged();
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(IsTargetLocked)) RefreshLocalCommands();
        };
        _localConnectionTimer.Tick += async (_, _) => await RefreshLocalConnectionAsync();
        _localConnectionTimer.Start();
        OnPropertyChanged(nameof(HasLocalConnection));

        async Task UsePackage(Func<LocalArchiveStore, LocalArchivePackageRow, CancellationToken, Task> action)
        {
            if (!CanActOnLocalPackage || SelectedLocalPackage is not { } row) return;
            _localBusy = true;
            LocalCheckText = null;
            RefreshLocalCommands();
            try
            {
                await RemovalReady;
                if (!_disposed && ReferenceEquals(row, SelectedLocalPackage))
                    await action(store(), row, CancellationToken.None);
            }
            catch (OperationCanceledException) { if (!_disposed) LocalCheckText = Get("Cancelled"); }
            catch (LocalArchiveException ex) { if (!_disposed) LocalCheckText = Message(ex); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { if (!_disposed) LocalCheckText = Get("Unavailable"); }
            finally
            {
                _localBusy = false;
                RefreshLocalCommands();
            }
        }
    }

    internal async Task RefreshImportedLocalPackagesAsync(IReadOnlyList<LocalArchiveImportResult> results)
    {
        if (_disposed || _localStore is not { } create || results.Count == 0) return;
        if (_localCatalog == null || _localStock == null || _localLoading || _localBusy)
        {
            await LoadLocalArchiveAsync();
            return;
        }
        try
        {
            var store = create();
            var catalog = await store.CatalogAsync();
            if (catalog == null || catalog.Manifest.Archive != _localCatalog.Manifest.Archive)
            {
                await LoadLocalArchiveAsync();
                return;
            }
            var states = _localStock.Files.ToDictionary(StringComparer.Ordinal);
            foreach (var result in results)
            {
                var package = catalog.Index.Products[result.Product].Packages.Single(p => p.Id == result.Package);
                var stock = await store.CheckStockAsync(catalog, package);
                foreach (var (path, state) in stock.Files) states[path] = state;
            }
            if (_disposed) return;
            _localCatalog = catalog;
            _localStock = new(states);
            UpdateLocalProducts(results.Select(result => result.Product).Distinct().ToArray());
            RebuildGameArchiveRows();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { await LoadLocalArchiveAsync(); }
    }

    internal async Task LoadLocalArchiveAsync(bool checkStock = false)
    {
        if (_disposed || _localBusy || _localStore is not { } store) return;
        _localRead?.Cancel();
        using var read = new CancellationTokenSource();
        _localRead = read;
        _localLoading = true;
        RefreshLocalCommands();
        OnPropertyChanged(nameof(LocalConnection));
            OnPropertyChanged(nameof(LocalConnectionDetails));
        OnPropertyChanged(nameof(LocalArchiveConnected));
        try
        {
            var archive = store();
            var catalog = await archive.CatalogAsync(read.Token);
            var stock = catalog == null ? null : await archive.CheckStockAsync(catalog, ct: read.Token);
            var columns = GameArchiveColumns;
            var prepareRows = IncludesSource(GameArchiveSource.Local) && !HasVariantFilters && LocalStatusFilter?.Key == null;
            var products = catalog == null ? new Dictionary<Guid, LocalArchiveProductRow>() : await Task.Run(() =>
            {
                var result = new Dictionary<Guid, LocalArchiveProductRow>();
                foreach (var product in catalog.Manifest.Products.Where(product => product.Packages.Length > 0))
                {
                    read.Token.ThrowIfCancellationRequested();
                    var row = new LocalArchiveProductRow(catalog, product, stock);
                    if (prepareRows) row.GameRow(columns, null, null, true, row.LocalState);
                    result.Add(product.Id, row);
                }
                return result;
            }, read.Token);
            if (_disposed || read.IsCancellationRequested) return;
            _localCatalog = catalog;
            _localStock = stock;
            _localConnected = catalog != null;
            _localError = null;
            _localProducts = products;
            OrderLocalProducts();
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (read.IsCancellationRequested || _disposed) return;
            _localConnected = false;
            _localError = ex is LocalArchiveException local ? Message(local) : Get("Unavailable");
        }
        finally
        {
            if (ReferenceEquals(_localRead, read))
            {
                _localRead = null;
                _localLoading = false;
                if (!_disposed)
                {
                    if (checkStock) LocalCheckText = _localError;
                    RefreshLocalCommands();
                    OnPropertyChanged(nameof(LocalConnection));
                    OnPropertyChanged(nameof(LocalConnectionDetails));
            OnPropertyChanged(nameof(LocalArchiveConnected));
                    OnPropertyChanged(nameof(ArchiveSummary));
                    OnPropertyChanged(nameof(ArchiveTotals));
                    RebuildArchiveLanguages();
                    RebuildGameArchiveRows();
                }
            }
        }
    }

    private async Task RefreshLocalConnectionAsync()
    {
        if (_localStore is not { } store || _disposed || _localBusy || _localLoading || _localCatalog is not { } catalog)
            return;
        try
        {
            await store().CheckConnectionAsync(catalog.Manifest.Archive);
            if (!_localConnected) await LoadLocalArchiveAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (_disposed || !_localConnected) return;
            _localConnected = false;
            _localError = GameArchiveStrings.Get("NotConnected", "Not connected");
            OnPropertyChanged(nameof(LocalConnection));
            OnPropertyChanged(nameof(LocalConnectionDetails));
            OnPropertyChanged(nameof(LocalArchiveConnected));
            RebuildGameArchiveRows();
            RefreshLocalCommands();
        }
    }

    private void UpdateLocalProducts(params Guid[] ids)
    {
        if (_localCatalog is not { } catalog) return;
        var rows = _localProducts;
        foreach (var id in ids.Distinct())
        {
            if (!catalog.Index.Products.TryGetValue(id, out var product) || product.Packages.Length == 0)
                rows.Remove(id);
            else
                rows[id] = new(catalog, product, _localStock);
        }
        OrderLocalProducts();
        RebuildArchiveLanguages();
        OnPropertyChanged(nameof(ArchiveSummary));
        OnPropertyChanged(nameof(ArchiveTotals));
    }

    private void OrderLocalProducts()
    {
        _orderedLocalProducts = _localProducts.Values.OrderBy(row => row.Product.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(row => row.Key.Id, StringComparer.Ordinal).ToArray();
        _localLanguages = _orderedLocalProducts.SelectMany(row => row.Packages.Select(package => package.RawLanguage))
            .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
    }

    private void RefreshLocalCommands()
    {
        VerifyLocalPackage?.NotifyCanExecuteChanged();
        EditLocalPackage?.NotifyCanExecuteChanged();
        InstallLocalPackage?.NotifyCanExecuteChanged();
        InstallLocalAdditional?.NotifyCanExecuteChanged();
        OpenLocalPackageFolder?.NotifyCanExecuteChanged();
        CheckGameArchive?.NotifyCanExecuteChanged();
        if (ShowLocalDetails) PrepareRemoval();
    }

    private void AddLocalGameRows(List<GameArchiveRow> rows)
    {
        if (!IncludesSource(GameArchiveSource.Local) || CleanupFilter?.Key != null || StatusFilter?.Key != null) return;
        var search = TitleSearch.Trim();
        foreach (var row in _orderedLocalProducts)
        {
            var title = row.Product.Title;
            if (search.Length != 0 && !title.Contains(search, StringComparison.CurrentCultureIgnoreCase) &&
                !row.Packages.Any(package => package.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase)))
                continue;
            var state = _localConnected ? row.LocalState : GameArchiveLocalState.Unavailable;
            if (LocalStatusFilter?.Key is { } filter && filter != state.ToString()) continue;
            if (row.GameRow(GameArchiveColumns, PlatformFilter?.Key, LanguageFilter?.Key, _localConnected, state) is { } match)
                rows.Add(match);
        }
    }
}

internal sealed class LocalArchiveProductRow(LocalArchiveCatalog catalog, LocalArchiveProduct product, LocalArchiveStock? stock)
{
    internal LocalArchiveProduct Product { get; } = product;
    internal GameArchiveProductKey Key { get; } = new(GameArchiveSource.Local, product.Id.ToString("N"));
    internal IReadOnlyList<LocalArchivePackageRow> Packages { get; } =
        product.Packages.Select(package => new LocalArchivePackageRow(catalog, product.Id, package, stock)).ToArray();
    internal string Size { get; } = StoreDiskSpaceHelper.FormatByteSize(product.Packages.SelectMany(LocalArchiveStore.Members)
        .Distinct(StringComparer.Ordinal).Aggregate(0L, (total, path) => StoreDiskSpaceHelper.SaturatingAdd(total, catalog.Index.Files[path].Bytes)));

    private GameArchiveLocalState? _localState;
    internal GameArchiveLocalState LocalState => _localState ??= EvaluateLocalState();

    private GameArchiveLocalState EvaluateLocalState()
    {
        var files = Packages.SelectMany(package => package.Files);
        return files.Any(file => file.State is LocalArchiveFileState.Changed or LocalArchiveFileState.Unavailable) ? GameArchiveLocalState.Problem :
            files.Any(file => file.State == LocalArchiveFileState.Missing) ? GameArchiveLocalState.Incomplete :
            files.Any(file => file.State is LocalArchiveFileState.Pending or LocalArchiveFileState.Stale) ? GameArchiveLocalState.Unchecked : GameArchiveLocalState.Ok;
    }

    private (string? Platform, string? Language, bool Connected, GameArchiveRow? Row)? _presentation;

    internal GameArchiveRow? GameRow(GogArchiveInventoryViewModel.ImportColumnLayout columns, string? platform, string? language, bool connected, GameArchiveLocalState state)
    {
        if (_presentation is { } cached && cached.Platform == platform && cached.Language == language && cached.Connected == connected)
            return cached.Row;
        var packages = platform == null && language == null ? Packages : Packages.Where(package =>
            (platform == null || platform == package.Platform) &&
            (language == null || string.Equals(language, package.RawLanguage, StringComparison.OrdinalIgnoreCase))).ToArray();
        var row = packages.Count == 0 ? null : new GameArchiveRow(Key, Product.Title,
            Product.Title, Key.Id, columns, historical: !connected, local: this, localPackages: packages, localState: state);
        _presentation = (platform, language, connected, row);
        return row;
    }
}

public sealed class LocalArchivePackageRow
{
    internal LocalArchivePackageRow(LocalArchiveCatalog catalog, Guid product, LocalArchivePackage package, LocalArchiveStock? stock)
    {
        Key = new(catalog.Manifest.Archive, product, package.Id);
        Name = package.Name;
        GameLink = package.GameLink;
        OriginHint = package.OriginHint;
        Platform = package.Platform.ToString();
        RawLanguage = package.Language;
        Version = package.Version ?? GameArchiveStrings.Get("Unknown", "Unknown");
        Type = Get(package.Type.ToString());
        IsMainGame = package.Type == LocalArchivePackageType.MainGame;
        Files = LocalArchiveStore.Members(package).Select(path => new LocalArchiveMemberRow(catalog.Index.Files[path], path == package.Entry,
            stock?.Files.GetValueOrDefault(path) ?? LocalArchiveFileState.Pending)).ToArray();
        Size = StoreDiskSpaceHelper.FormatByteSize(Files.Aggregate(0L, (total, file) => StoreDiskSpaceHelper.SaturatingAdd(total, file.File.Bytes)));
    }

    internal LocalArchivePackageKey Key { get; }
    internal LocalArchiveGameLink? GameLink { get; }
    public string? OriginHint { get; }
    internal string? RawLanguage { get; }
    internal bool IsMainGame { get; }
    internal bool IsComplete => Files.All(file => file.Available);
    internal bool IsConfirmed => Files.All(file => file.State == LocalArchiveFileState.Confirmed);
    internal bool CanInstall => Files.All(file => file.State is not (LocalArchiveFileState.Missing or LocalArchiveFileState.Unavailable));
    public string Name { get; }
    public string Platform { get; }
    public string Version { get; }
    public string Type { get; }
    public string Language => RawLanguage ?? GameArchiveStrings.Get("Unknown", "Unknown");
    public string Size { get; }
    public string Stock => Files.Any(file => file.State == LocalArchiveFileState.Pending) ? Get("Pending")
        : Get(IsComplete ? "Complete" : "Incomplete");
    public string Integrity => IsConfirmed ? Get("Confirmed") :
        Get(Files.Any(file => file.State == LocalArchiveFileState.Changed) ? "Changed" :
            Files.Any(file => file.State == LocalArchiveFileState.Missing) ? "Missing" :
            Files.Any(file => file.State == LocalArchiveFileState.Unavailable) ? "UnavailablePart" :
            Files.Any(file => file.State == LocalArchiveFileState.Stale) ? "Stale" : "Pending");
    public IReadOnlyList<LocalArchiveMemberRow> Files { get; }
    internal string TechnicalDetails => $"{Key.Archive:D} / {Key.Product:D} / {Key.Package:D}" + Environment.NewLine +
        string.Join(Environment.NewLine, Files.Select(file => $"{file.Path} · SHA-256 {file.File.Sha256}" +
            (file.File.Observation is { } observation ? " · " + observation : "") +
            (file.File.CheckedAt is { } time ? " · " + time.ToLocalTime().ToString("g") : "")));
}

public sealed class LocalArchiveMemberRow
{
    internal LocalArchiveMemberRow(LocalArchiveFile file, bool entry, LocalArchiveFileState state)
    {
        File = file;
        State = state;
        Role = Get(entry ? "EntryFile" : "CompanionFile");
    }

    internal LocalArchiveFile File { get; }
    internal LocalArchiveFileState State { get; }
    internal bool Available => State is not (LocalArchiveFileState.Missing or LocalArchiveFileState.Unavailable or LocalArchiveFileState.Pending);
    public string Role { get; }
    public string Path => File.Path;
    public string Size => StoreDiskSpaceHelper.FormatByteSize(File.Bytes);
    public string Status => Get(State == LocalArchiveFileState.Unavailable ? "UnavailablePart" : State.ToString());
}
