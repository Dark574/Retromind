using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public enum GogDlcCatalogFilter
{
    All,
    Updates,
    Linux,
    Windows,
    WithoutInstaller
}

public sealed record GogDlcFilterOption(GogDlcCatalogFilter Value, string Label);

public sealed record GogDlcInstallBatchResult(
    IReadOnlySet<string> InstalledProductIds,
    string Message,
    IReadOnlySet<string>? IncompleteProductIds = null)
{
    internal IReadOnlyDictionary<string, GogDlcInstallationState>? InstalledStates { get; init; }
}

public partial class GogDlcDialogViewModel : ViewModelBase, IDisposable
{
    private readonly GogInstallService _gogInstallService;
    private readonly string _gameId;
    private readonly GogInstallPlatform? _installedPlatform;
    private readonly string? _verifiedLanguage;
    private readonly Func<IReadOnlyList<GogDlcCatalogEntry>, bool, CancellationToken, Task<GogDlcInstallBatchResult>>? _installAsync;
    private readonly Action<bool>? _updateAvailabilityChanged;
    private readonly Dictionary<string, GogDlcInstallationState> _installedDlcs;
    private readonly HashSet<string> _installedProductIds;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private IReadOnlyList<GogDlcCatalogEntry> _allEntries = Array.Empty<GogDlcCatalogEntry>();
    private int _selectedCount;
    private bool _disposed;
    private Func<Task<bool>>? _retrySaveAsync;
    private DesktopStorePersistence? _storePersistence;
    private MediaItem? _saveItem;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private GogDlcFilterOption _selectedFilter;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowList))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    private bool _isLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    [NotifyPropertyChangedFor(nameof(ShowList))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInteractionEnabled))]
    private bool _isInstalling;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusMessage))]
    private string _statusMessage = string.Empty;

    private bool _keepOfflineInstallers;

    public RangeObservableCollection<GogDlcCatalogEntry> FilteredDlcs { get; } = new();
    public IReadOnlyList<GogDlcFilterOption> FilterOptions { get; }

    public string DialogTitleText => T("Gog.Dlc.DialogTitle", "Manage GOG DLCs");
    public string HeaderText => T("Gog.Dlc.Header", "Owned DLCs");
    public string SearchPlaceholderText => T("Gog.Dlc.SearchPlaceholder", "Search by title or GOG ID...");
    public string RefreshText => T("Gog.Dlc.Refresh", "Refresh");
    public string CloseText => Strings.Button_Close;
    public string SelectAllFilteredText => T("Gog.Dlc.SelectAllFiltered", "Select all available");
    public string ClearSelectionText => T("Gog.Dlc.ClearSelection", "Clear selection");
    public string InstallSelectionText => T("Gog.Dlc.InstallSelection", "Install / update selection");
    public string RetrySaveText => T("Gog.Dlc.RetrySave", "Retry library save");
    public bool IsSavePending => _saveItem != null && _storePersistence?.IsDlcSavePending(_saveItem) == true;
    public string LoadingText => T("Gog.Dlc.Loading", "Loading DLCs from GOG...");
    public string EmptyStateText => T("Gog.Dlc.EmptyState", "No DLCs match the current filter.");
    public string UpToDateText => T("Gog.Dlc.UpToDate", "Up to date");
    public string UpdateAvailableText => T("Gog.Dlc.UpdateAvailable", "Update available");
    public string UpdateUnknownText => T("Gog.Dlc.UpdateUnknown", "Installed · update status unknown");
    public string MainGameRequiredText => T(
        "Gog.Dlc.MainGameRequired",
        "Install the main game before installing DLCs.");
    public bool ShowOneTimeArchiving { get; }
    public bool CanArchiveInstallers { get; }
    public bool ShowAutomaticArchiving => CanArchiveInstallers && !ShowOneTimeArchiving;
    public bool KeepOfflineInstallers
    {
        get => CanArchiveInstallers && (!ShowOneTimeArchiving || _keepOfflineInstallers);
        set
        {
            if (CanArchiveInstallers && ShowOneTimeArchiving)
                SetProperty(ref _keepOfflineInstallers, value);
        }
    }

    public string KeepOfflineInstallersHint => !CanArchiveInstallers
        ? T("GameArchive.Configuration.OpenSettings", "Set up the game archive in Settings → Game archive.") : T(
        "Gog.Dlc.KeepOfflineInstallersHint",
        "Stores the installers for the selected DLCs in the configured GOG archive.");

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);
    public bool ShowList => !IsLoading && !HasError && FilteredDlcs.Count > 0;
    public bool ShowEmptyState => !IsLoading && !HasError && FilteredDlcs.Count == 0;
    public bool IsInteractionEnabled => !IsLoading && !IsInstalling;
    public bool CanInstallDlcs => _installedPlatform.HasValue && _installAsync != null;
    public bool ShowMainGameRequired => !CanInstallDlcs;
    public int SelectedCount => _selectedCount;
    public string SelectionText => string.Format(
        CultureInfo.CurrentCulture,
        T("Gog.Dlc.SelectionFormat", "Selected: {0:N0}"),
        SelectedCount);

    public string SummaryText => string.Format(
        CultureInfo.CurrentCulture,
        T("Gog.Dlc.SummaryFormat", "{0:N0} owned · {1:N0} installed · {2:N0} updates · {3:N0} currently without Linux/Windows installer"),
        _allEntries.Count,
        _allEntries.Count(static entry => entry.IsInstalled),
        _allEntries.Count(static entry => entry.HasUpdateAvailable),
        _allEntries.Count(static entry => !entry.HasInstaller));

    public IAsyncRelayCommand RefreshCommand { get; }
    public IAsyncRelayCommand InstallSelectedCommand { get; }
    public IAsyncRelayCommand RetrySaveCommand { get; }
    public IRelayCommand SelectAllFilteredCommand { get; }
    public IRelayCommand ClearSelectionCommand { get; }
    public IRelayCommand CloseCommand { get; }

    public event Action? RequestClose;

    public GogDlcDialogViewModel(
        GogInstallService gogInstallService,
        string gameId,
        GogInstallPlatform? installedPlatform = null,
        IEnumerable<GogDlcInstallationState>? installedDlcs = null,
        Func<IReadOnlyList<GogDlcCatalogEntry>, bool, CancellationToken, Task<GogDlcInstallBatchResult>>? installAsync = null,
        Action<bool>? updateAvailabilityChanged = null,
        bool keepOfflineInstallers = false, bool canArchiveInstallers = true, string? verifiedLanguage = null)
    {
        _gogInstallService = gogInstallService ?? throw new ArgumentNullException(nameof(gogInstallService));
        if (string.IsNullOrWhiteSpace(gameId))
            throw new ArgumentException("Game ID is required.", nameof(gameId));

        _gameId = gameId;
        _installedPlatform = installedPlatform;
        _verifiedLanguage = verifiedLanguage;
        _installAsync = installAsync;
        _updateAvailabilityChanged = updateAvailabilityChanged;
        CanArchiveInstallers = canArchiveInstallers;
        ShowOneTimeArchiving = !keepOfflineInstallers;
        _installedDlcs = installedDlcs?
            .Where(static state => !string.IsNullOrWhiteSpace(state.ProductId))
            .GroupBy(static state => state.ProductId.Trim(), StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.Last(), StringComparer.Ordinal) ??
            new Dictionary<string, GogDlcInstallationState>(StringComparer.Ordinal);
        _installedProductIds = _installedDlcs.Keys.ToHashSet(StringComparer.Ordinal);
        FilterOptions =
        [
            new(GogDlcCatalogFilter.All, T("Gog.Dlc.FilterAll", "All DLCs")),
            new(GogDlcCatalogFilter.Updates, T("Gog.Dlc.FilterUpdates", "Updates")),
            new(GogDlcCatalogFilter.Linux, T("Gog.Dlc.FilterLinux", "Linux installer")),
            new(GogDlcCatalogFilter.Windows, T("Gog.Dlc.FilterWindows", "Windows installer")),
            new(GogDlcCatalogFilter.WithoutInstaller, T("Gog.Dlc.FilterWithoutInstaller", "Currently no Linux/Windows installer"))
        ];
        _selectedFilter = FilterOptions[0];

        RefreshCommand = new AsyncRelayCommand(LoadAsync, () => IsInteractionEnabled);
        InstallSelectedCommand = new AsyncRelayCommand(InstallSelectedAsync, CanInstallSelection);
        RetrySaveCommand = new AsyncRelayCommand(RetrySaveAsync, () => IsSavePending && IsInteractionEnabled);
        SelectAllFilteredCommand = new RelayCommand(SelectAllFiltered, () => IsInteractionEnabled);
        ClearSelectionCommand = new RelayCommand(ClearSelection, () => IsInteractionEnabled && SelectedCount > 0);
        CloseCommand = new RelayCommand(() => RequestClose?.Invoke());
        _gogInstallService.OfferObserved += OnOfferObserved;
    }

    private void OnOfferObserved(GogObservedOffer offer) => Dispatcher.UIThread.Post(() =>
    {
        if (_disposed || IsLoading || IsInstalling || offer.Product.BaseProductId != _gameId ||
            offer.Offer.Platform != _installedPlatform ||
            _verifiedLanguage != null && offer.Offer.Language != _verifiedLanguage ||
            !_installedDlcs.TryGetValue(offer.Product.Id, out var installed))
            return;
        var package = offer.ToPackage();
        var signature = GogInstallerFingerprint.BuildSignature(package);
        if (_verifiedLanguage == null && signature != installed.InstalledProviderSignature &&
            offer.Offer.Language is not ("en" or "neutral")) return;
        var entry = _allEntries.FirstOrDefault(entry => entry.ProductId == offer.Product.Id);
        if (entry == null || !entry.ApplyProviderOffer(installed, new(offer.Offer.Platform, package.Version, "")
            { ProviderSignature = signature }, offer.CheckedAt))
            return;
        ApplyFilter();
        if (_allEntries.Any(entry => entry.HasUpdateAvailable))
            _updateAvailabilityChanged?.Invoke(true);
        else if (_allEntries.Where(entry => entry.IsInstalled).All(entry => entry.UpdateState == GogDlcUpdateState.UpToDate))
            _updateAvailabilityChanged?.Invoke(false);
    });

    private async Task<GogInstallerPackage?> TryResolveDlcIdentityAsync(string productId, GogInstallPlatform platform,
        CancellationToken ct)
    {
        try
        {
            return await _gogInstallService.ResolveConfirmedDlcUpdatePackageAsync(productId, _gameId, platform, _verifiedLanguage, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException)
        {
            return null;
        }
    }

    public async Task LoadAsync()
    {
        if (_disposed || IsLoading)
            return;

        IsLoading = true;
        ErrorMessage = string.Empty;
        RefreshCommand.NotifyCanExecuteChanged();
        RetrySaveCommand.NotifyCanExecuteChanged();
        RefreshPresentationState();

        try
        {
            var dlcs = await _gogInstallService
                .GetOwnedDlcCatalogAsync(_gameId, _lifetimeCts.Token);
            if (_installedPlatform is { } platform)
                dlcs = await GogDlcUpdateComparer.ResolveInstalledIdentitiesAsync(dlcs, _installedDlcs.Values,
                    platform, TryResolveDlcIdentityAsync, _lifetimeCts.Token);

            var linuxText = T("Gog.Install.PlatformLinux", "Linux");
            var windowsText = T("Gog.Install.PlatformWindows", "Windows");
            var noInstallerText = T("Gog.Dlc.NoSeparateInstaller", "Currently no Linux/Windows offline installer");
            var detailsUnavailableText = T("Gog.Dlc.InstallerDetailsUnavailable", "Installer details unavailable");

            foreach (var entry in _allEntries)
                entry.SelectionChanged -= OnEntrySelectionChanged;

            _selectedCount = 0;
            _allEntries = dlcs
                .Select(dlc => new GogDlcCatalogEntry(
                    dlc,
                    linuxText,
                    windowsText,
                    dlc.DetailsUnavailable ? detailsUnavailableText : noInstallerText,
                    UpToDateText,
                    UpdateAvailableText,
                    UpdateUnknownText,
                    _installedPlatform,
                    _installedProductIds.Contains(dlc.ProductId),
                    _installedDlcs.GetValueOrDefault(dlc.ProductId)))
                .OrderBy(static entry => entry.Title, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(static entry => entry.ProductId, StringComparer.Ordinal)
                .ToArray();

            foreach (var entry in _allEntries)
                entry.SelectionChanged += OnEntrySelectionChanged;

            ApplyFilter();
            _updateAvailabilityChanged?.Invoke(_allEntries.Any(static entry => entry.HasUpdateAvailable));
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GOG] DLC catalog load failed: {ex.Message}");
            ErrorMessage = string.Format(
                CultureInfo.CurrentCulture,
                T("Gog.Dlc.LoadFailedFormat", "DLCs could not be loaded: {0}"),
                ex.Message);
            FilteredDlcs.Clear();
        }
        finally
        {
            IsLoading = false;
            RefreshCommand.NotifyCanExecuteChanged();
            RetrySaveCommand.NotifyCanExecuteChanged();
            RefreshPresentationState();
        }
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    partial void OnSelectedFilterChanged(GogDlcFilterOption value) => ApplyFilter();

    partial void OnIsInstallingChanged(bool value)
    {
        RefreshCommand.NotifyCanExecuteChanged();
        InstallSelectedCommand.NotifyCanExecuteChanged();
        RetrySaveCommand.NotifyCanExecuteChanged();
        SelectAllFilteredCommand.NotifyCanExecuteChanged();
        ClearSelectionCommand.NotifyCanExecuteChanged();
    }

    private bool CanInstallSelection() =>
        CanInstallDlcs && IsInteractionEnabled && !IsSavePending && SelectedCount > 0;

    private async Task InstallSelectedAsync()
    {
        if (_installAsync == null || !CanInstallSelection())
            return;

        var selected = _allEntries.Where(static entry => entry.IsSelected && entry.IsSelectionEnabled).ToArray();
        if (selected.Length == 0)
            return;

        IsInstalling = true;
        StatusMessage = string.Empty;
        try
        {
            var result = await _installAsync(
                selected,
                KeepOfflineInstallers,
                _lifetimeCts.Token);
            foreach (var productId in result.InstalledProductIds)
            {
                _installedProductIds.Add(productId);
                var installed = result.InstalledStates?.GetValueOrDefault(productId);
                if (installed != null)
                    _installedDlcs[productId] = installed;
                var entry = _allEntries.FirstOrDefault(candidate =>
                    string.Equals(candidate.ProductId, productId, StringComparison.Ordinal));
                if (entry == null)
                    continue;

                if (installed != null)
                {
                    entry.MarkInstalledAsCurrent(installed.InstalledProviderSignature != null);
                }
                else
                {
                    entry.MarkInstalledAsCurrent();
                    RememberInstalledState(entry);
                }
            }

            foreach (var productId in result.IncompleteProductIds?.AsEnumerable() ?? [])
            {
                _installedProductIds.Remove(productId);
                _installedDlcs[productId] = result.InstalledStates?.GetValueOrDefault(productId) ??
                    new GogDlcInstallationState { ProductId = productId, Incomplete = true };
                if (_allEntries.FirstOrDefault(entry => entry.ProductId == productId) is not { } entry)
                    continue;
                entry.MarkIncomplete();
            }

            StatusMessage = result.Message;
            ApplyFilter();
            _updateAvailabilityChanged?.Invoke(_allEntries.Any(static entry => entry.HasUpdateAvailable));
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GOG] DLC installation failed: {ex.Message}");
            StatusMessage = string.Format(
                CultureInfo.CurrentCulture,
                T("Gog.Dlc.InstallFailedFormat", "DLC installation / update failed: {0}"),
                ex.Message);
        }
        finally
        {
            IsInstalling = false;
            RefreshPresentationState();
        }
    }

    internal void ConnectSaveStatus(DesktopStorePersistence persistence, MediaItem item,
        Func<Task<bool>> retrySave)
    {
        _storePersistence = persistence;
        _saveItem = item;
        _retrySaveAsync = retrySave;
        persistence.DlcSaveChanged += OnPendingSaveChanged;
        if (IsSavePending)
            OnPendingSaveChanged(item);
    }

    private void OnPendingSaveChanged(MediaItem item)
    {
        if (!ReferenceEquals(item, _saveItem))
            return;

        OnPropertyChanged(nameof(IsSavePending));
        RetrySaveCommand.NotifyCanExecuteChanged();
        InstallSelectedCommand.NotifyCanExecuteChanged();
        if (IsSavePending)
            StatusMessage = DesktopPersistenceCoordinator.OperationSavePendingMessage();
        else if (StatusMessage == DesktopPersistenceCoordinator.OperationSavePendingMessage())
            StatusMessage = string.Empty;
    }

    private async Task RetrySaveAsync()
    {
        if (_retrySaveAsync is not { } save || !IsInteractionEnabled)
            return;

        IsInstalling = true;
        try
        {
            await save();
            if (!IsSavePending)
                StatusMessage = T("Gog.Dlc.SaveCompleted", "DLC status saved to the library.");
        }
        finally
        {
            IsInstalling = false;
        }
    }

    private void SelectAllFiltered()
    {
        foreach (var entry in FilteredDlcs)
        {
            if (entry.IsSelectionEnabled)
                entry.IsSelected = true;
        }
    }

    private void ClearSelection()
    {
        foreach (var entry in _allEntries)
            entry.IsSelected = false;
    }

    private void RememberInstalledState(GogDlcCatalogEntry entry)
    {
        var metadata = entry.CurrentInstallerMetadata;
        _installedDlcs[entry.ProductId] = new GogDlcInstallationState
        {
            ProductId = entry.ProductId,
            Title = entry.Title,
            Platform = _installedPlatform == GogInstallPlatform.Windows ? "windows" : "linux",
            InstalledVersion = metadata?.Version,
            InstalledInstallerSignature = metadata?.Signature
        };
    }

    private void OnEntrySelectionChanged(GogDlcCatalogEntry entry)
    {
        _selectedCount += entry.IsSelected ? 1 : -1;
        _selectedCount = Math.Max(0, _selectedCount);
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(SelectionText));
        InstallSelectedCommand.NotifyCanExecuteChanged();
        ClearSelectionCommand.NotifyCanExecuteChanged();
    }

    private void ApplyFilter()
    {
        if (_disposed)
            return;

        IEnumerable<GogDlcCatalogEntry> query = _allEntries;
        query = SelectedFilter.Value switch
        {
            GogDlcCatalogFilter.Updates => query.Where(static entry => entry.HasUpdateAvailable),
            GogDlcCatalogFilter.Linux => query.Where(static entry => entry.HasLinuxInstaller),
            GogDlcCatalogFilter.Windows => query.Where(static entry => entry.HasWindowsInstaller),
            GogDlcCatalogFilter.WithoutInstaller => query.Where(static entry => !entry.HasInstaller),
            _ => query
        };

        var filter = SearchText.Trim();
        if (filter.Length > 0)
            query = query.Where(entry => entry.Matches(filter));

        FilteredDlcs.ReplaceAll(query);
        RefreshPresentationState();
    }

    private void RefreshPresentationState()
    {
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(ShowList));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(SelectionText));
        InstallSelectedCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _gogInstallService.OfferObserved -= OnOfferObserved;
        if (_storePersistence != null)
            _storePersistence.DlcSaveChanged -= OnPendingSaveChanged;
        foreach (var entry in _allEntries)
            entry.SelectionChanged -= OnEntrySelectionChanged;
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();
    }
}

public sealed partial class GogDlcCatalogEntry : ObservableObject
{
    private readonly string _searchIndex;

    public string ProductId { get; }
    public string Title { get; }
    public bool HasLinuxInstaller { get; }
    public bool HasWindowsInstaller { get; }
    public bool HasInstaller => HasLinuxInstaller || HasWindowsInstaller;
    public string InstallerPlatformsText { get; }
    public bool IsInstallableForCurrentPlatform { get; }
    public bool IsSelectionEnabled =>
        IsInstallableForCurrentPlatform && (!IsInstalled || HasUpdateAvailable);
    public GogDlcInstallerMetadata? CurrentInstallerMetadata { get; private set; }
    private DateTimeOffset _offerCheckedAt;
    public GogDlcUpdateState UpdateState { get; private set; }
    public bool HasUpdateAvailable => UpdateState == GogDlcUpdateState.UpdateAvailable;
    private bool _incomplete;
    public string StatusText => _incomplete
        ? Strings.ResourceManager.GetString("Gog.Dlc.Incomplete", Strings.Culture) ?? "Incomplete · retry installation"
        : IsInstalled
        ? UpdateState switch
        {
            GogDlcUpdateState.UpToDate => _upToDateText,
            GogDlcUpdateState.UpdateAvailable => _updateAvailableText,
            _ => _updateUnknownText
        }
        : InstallerPlatformsText;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSelectionEnabled))]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private bool _isInstalled;

    private readonly string _upToDateText;
    private readonly string _updateAvailableText;
    private readonly string _updateUnknownText;

    public event Action<GogDlcCatalogEntry>? SelectionChanged;

    public GogDlcCatalogEntry(
        GogDlcCatalogItem item,
        string linuxText,
        string windowsText,
        string noInstallerText,
        string upToDateText,
        string updateAvailableText,
        string updateUnknownText,
        GogInstallPlatform? installedPlatform,
        bool isInstalled,
        GogDlcInstallationState? installedState)
    {
        ProductId = item.ProductId;
        Title = item.Title;
        HasLinuxInstaller = item.AvailableInstallerPlatforms.Contains(GogInstallPlatform.Linux);
        HasWindowsInstaller = item.AvailableInstallerPlatforms.Contains(GogInstallPlatform.Windows);
        IsInstallableForCurrentPlatform = installedPlatform switch
        {
            GogInstallPlatform.Linux => HasLinuxInstaller,
            GogInstallPlatform.Windows => HasWindowsInstaller,
            _ => false
        };
        _upToDateText = upToDateText;
        _updateAvailableText = updateAvailableText;
        _updateUnknownText = updateUnknownText;
        _incomplete = installedState?.Incomplete == true;
        _isInstalled = isInstalled && !_incomplete;
        CurrentInstallerMetadata = installedPlatform.HasValue
            ? item.GetInstallerMetadata(installedPlatform.Value)
            : null;
        UpdateState = installedState != null
            ? GogDlcUpdateComparer.Evaluate(installedState, CurrentInstallerMetadata)
            : isInstalled ? GogDlcUpdateState.UpToDate : GogDlcUpdateState.Unknown;

        var platforms = new List<string>(2);
        if (HasLinuxInstaller)
            platforms.Add(linuxText);
        if (HasWindowsInstaller)
            platforms.Add(windowsText);

        InstallerPlatformsText = platforms.Count > 0
            ? string.Join(" · ", platforms)
            : noInstallerText;
        _searchIndex = $"{Title}\n{ProductId}";
    }

    partial void OnIsSelectedChanged(bool value) => SelectionChanged?.Invoke(this);

    partial void OnIsInstalledChanged(bool value)
    {
        if (value && IsSelected)
            IsSelected = false;
    }

    internal bool ApplyProviderOffer(GogDlcInstallationState installed, GogDlcInstallerMetadata metadata, DateTimeOffset checkedAt)
    {
        if (checkedAt < _offerCheckedAt) return false;
        _offerCheckedAt = checkedAt;
        CurrentInstallerMetadata = metadata;
        UpdateState = GogDlcUpdateComparer.Evaluate(installed, metadata);
        if (!IsSelectionEnabled) IsSelected = false;
        OnPropertyChanged(nameof(CurrentInstallerMetadata));
        OnPropertyChanged(nameof(HasUpdateAvailable));
        OnPropertyChanged(nameof(IsSelectionEnabled));
        OnPropertyChanged(nameof(StatusText));
        return true;
    }

    public void MarkInstalledAsCurrent(bool hasProviderIdentity = true)
    {
        _incomplete = false;
        UpdateState = hasProviderIdentity ? GogDlcUpdateState.UpToDate : GogDlcUpdateState.Unknown;
        IsInstalled = true;
        IsSelected = false;
        OnPropertyChanged(nameof(HasUpdateAvailable));
        OnPropertyChanged(nameof(IsSelectionEnabled));
        OnPropertyChanged(nameof(StatusText));
    }

    internal void MarkIncomplete()
    {
        _incomplete = true;
        UpdateState = IsInstallableForCurrentPlatform ? GogDlcUpdateState.UpdateAvailable : GogDlcUpdateState.Unknown;
        IsInstalled = false;
        OnPropertyChanged(nameof(HasUpdateAvailable));
        OnPropertyChanged(nameof(IsSelectionEnabled));
        OnPropertyChanged(nameof(StatusText));
    }

    public bool Matches(string filter) =>
        _searchIndex.Contains(filter, StringComparison.CurrentCultureIgnoreCase);
}
