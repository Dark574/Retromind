using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Retromind.Helpers;
using Retromind.Models.Stores;
using Retromind.Resources;

namespace Retromind.ViewModels;

public partial class GogPickerDialogViewModel : ViewModelBase, IDisposable
{
    private readonly IReadOnlyList<GogPickerGameEntry> _allEntries;
    private readonly bool _singleSelection;
    private readonly string _providerDisplayName;
    private readonly bool _isItch;
    private CancellationTokenSource? _filterCts;
    private int _selectedCount;
    private bool _disposed;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private bool _onlyNewInNode = true;

    [ObservableProperty]
    private StoreCollectionFilterOption? _selectedCollectionFilter;

    public RangeObservableCollection<GogPickerGameEntry> FilteredGames { get; } = new();
    public IReadOnlyList<StoreCollectionFilterOption> CollectionFilters { get; }
    public bool ShowCollectionFilter => CollectionFilters.Any(option => option.CollectionId.HasValue);
    public string CollectionFilterLabel => T("Itch.Picker.CollectionFilter", "Filter by collection");

    public string DialogTitleText => _singleSelection
        ? string.Format(
            CultureInfo.CurrentCulture,
            T("Store.Link.DialogTitleFormat", "Link {0} game"),
            _providerDisplayName)
        : string.Format(
            CultureInfo.CurrentCulture,
            T("Store.Picker.DialogTitleFormat", "Select {0} media"),
            _providerDisplayName);
    public string HeaderText => _singleSelection
        ? string.Format(
            CultureInfo.CurrentCulture,
            T("Store.Link.HeaderFormat", "Select the matching game from your {0} library"),
            _providerDisplayName)
        : string.Format(
            CultureInfo.CurrentCulture,
            T("Store.Picker.HeaderFormat", "{0} library"),
            _providerDisplayName);
    public string OnlyNewInNodeText => _isItch ? T("Itch.Picker.OnlyNew", "Only new in the library") : T("Gog.Picker.OnlyNewInNode", "Only new in this category");
    public string SearchPlaceholderText => !_showTechnicalIds ? T("Itch.Archive.SearchGames", "Search by title or platform…") : string.Format(
        CultureInfo.CurrentCulture,
        T("Store.Picker.SearchPlaceholderFormat", "Search by title, {0} ID, or platform..."),
        _providerDisplayName);
    public string SelectAllFilteredText => _isItch ? T("Itch.Picker.SelectAllShown", "Select all shown") : T("Gog.Picker.SelectAllFiltered", "Select all filtered");
    public string ClearFilteredSelectionText => T("Gog.Picker.ClearSelection", "Clear selection");
    public string EmptyStateText => T("Gog.Picker.EmptyState", "No matches for the current filter.");
    private readonly bool _showTechnicalIds;
    private readonly string? _selectionText;
    public string AddSelectionText => _selectionText ?? (_singleSelection
        ? T("Gog.Link.Apply", "Link game")
        : T("Gog.Picker.AddSelection", "Add selection"));
    public string CancelText => Strings.Button_Cancel;
    public string CatalogNotice { get; }
    public bool HasCatalogNotice => CatalogNotice.Length > 0;
    public bool ShowOnlyNewInNodeFilter => !_singleSelection;
    public bool ShowBulkSelectionActions => !_singleSelection;

    public int TotalCount => _allEntries.Count;
    public int FilteredCount => FilteredGames.Count;
    public int SelectedCount => _selectedCount;
    public bool ShowEmptyState => FilteredCount == 0;
    public string CounterText => string.Format(
        CultureInfo.CurrentCulture,
        T("Gog.Picker.CounterFormat", "Filtered: {0:N0} / {1:N0}   Selected: {2:N0}"),
        FilteredCount,
        TotalCount,
        SelectedCount);

    public IRelayCommand SelectAllFilteredCommand { get; }
    public IRelayCommand ClearFilteredSelectionCommand { get; }
    public IRelayCommand ApplyCommand { get; }
    public IRelayCommand CancelCommand { get; }

    public event Action<bool>? RequestClose;

    public GogPickerDialogViewModel(
        IEnumerable<StoreGameRecord> games,
        IReadOnlySet<string> existingInTargetNode,
        IReadOnlyDictionary<string, int> usageByGameId,
        bool singleSelection = false,
        string? initialSearchText = null,
        string providerId = StoreProviderIds.Gog,
        string providerDisplayName = "GOG",
        string? catalogNotice = null, string? selectionText = null, bool showTechnicalIds = true)
    {
        if (games == null) throw new ArgumentNullException(nameof(games));
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerDisplayName);

        _singleSelection = singleSelection;
        _selectionText = selectionText;
        _showTechnicalIds = showTechnicalIds;
        _isItch = providerId == StoreProviderIds.Itch;
        CatalogNotice = catalogNotice ?? "";
        _providerDisplayName = providerDisplayName.Trim();
        _onlyNewInNode = !singleSelection && !_isItch;
        _searchText = initialSearchText?.Trim() ?? string.Empty;

        var existingIds = existingInTargetNode ?? new HashSet<string>(StringComparer.Ordinal);
        var usage = usageByGameId ?? new Dictionary<string, int>(StringComparer.Ordinal);
        var statusAlreadyInNode = _isItch ? T("Itch.Picker.InLibrary", "Already in the library") : T("Gog.Picker.StatusAlreadyInNode", "Already in this category");
        var statusLinkedFormat = T("Gog.Picker.StatusLinkedFormat", "Already linked {0}x");
        var statusNew = T("Gog.Picker.StatusNew", "New");

        _allEntries = games
            .Where(g => string.Equals(g.ProviderId, providerId.Trim(), StringComparison.OrdinalIgnoreCase))
            .Where(g => !string.IsNullOrWhiteSpace(g.StoreGameId))
            .GroupBy(g => g.StoreGameId, StringComparer.Ordinal)
            .Select(group =>
            {
                var best = group
                    .OrderByDescending(g => !string.IsNullOrWhiteSpace(g.Title))
                    .ThenBy(g => g.Title, StringComparer.OrdinalIgnoreCase)
                    .First();

                var usageCount = usage.TryGetValue(group.Key, out var count) ? count : 0;
                var isInCurrentNode = existingIds.Contains(group.Key);
                return new GogPickerGameEntry(
                    best,
                    isInCurrentNode,
                    usageCount,
                    statusAlreadyInNode,
                    statusLinkedFormat,
                    statusNew,
                    _providerDisplayName, showTechnicalIds);
            })
            .OrderBy(e => e.SortTitle, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.StoreGameId, StringComparer.Ordinal)
            .ToArray();

        CollectionFilters = _isItch
            ? [new StoreCollectionFilterOption(null, T("Itch.Picker.AllGames", "All games")),
                new StoreCollectionFilterOption(null, T("Itch.Picker.OwnedAndBundles", "Owned and bundled games only"))
                { OwnedAndBundlesOnly = true },
                .. _allEntries.SelectMany(entry => entry.Game.Collections)
                    .DistinctBy(collection => collection.Id)
                    .OrderBy(collection => collection.Title, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(collection => collection.Id)
                    .Select(collection => new StoreCollectionFilterOption(collection.Id, collection.IsPrivate
                        ? string.Format(T("Itch.Collections.Private", "{0} (private)"), collection.Title) : collection.Title))]
            : [];
        _selectedCollectionFilter = CollectionFilters.FirstOrDefault();

        foreach (var entry in _allEntries)
            entry.SelectionChanged += OnEntrySelectionChanged;

        SelectAllFilteredCommand = new RelayCommand(SelectAllFiltered);
        ClearFilteredSelectionCommand = new RelayCommand(ClearFilteredSelection);
        ApplyCommand = new RelayCommand(() => RequestClose?.Invoke(true), () => SelectedCount > 0);
        CancelCommand = new RelayCommand(() => RequestClose?.Invoke(false));

        ApplyFilterCore();
    }

    partial void OnSearchTextChanged(string value) => ScheduleFilter();

    partial void OnOnlyNewInNodeChanged(bool value) => ScheduleFilter();

    partial void OnSelectedCollectionFilterChanged(StoreCollectionFilterOption? value) => ApplyFilterCore();

    public IReadOnlyList<StoreGameRecord> GetSelectedGames()
        => _allEntries.Where(e => e.IsSelected).Select(e => e.Game).ToList();

    private void OnEntrySelectionChanged(GogPickerGameEntry entry)
    {
        if (_singleSelection && entry.IsSelected)
        {
            foreach (var other in _allEntries)
            {
                if (!ReferenceEquals(other, entry) && other.IsSelected)
                    other.IsSelected = false;
            }
        }

        if (entry.IsSelected)
            _selectedCount++;
        else if (_selectedCount > 0)
            _selectedCount--;

        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(CounterText));
        ApplyCommand.NotifyCanExecuteChanged();
    }

    private void SelectAllFiltered()
    {
        foreach (var entry in FilteredGames)
        {
            if (entry.IsSelectionEnabled && !entry.IsSelected)
                entry.IsSelected = true;
        }
    }

    private void ClearFilteredSelection()
    {
        foreach (var entry in FilteredGames)
        {
            if (entry.IsSelected)
                entry.IsSelected = false;
        }
    }

    private void ScheduleFilter()
    {
        if (_disposed)
            return;

        _ = ApplyFilterDebouncedAsync();
    }

    private async Task ApplyFilterDebouncedAsync()
    {
        _filterCts?.Cancel();
        _filterCts?.Dispose();
        _filterCts = new CancellationTokenSource();

        var ct = _filterCts.Token;
        try
        {
            await Task.Delay(140, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_disposed || ct.IsCancellationRequested)
            return;

        await UiThreadHelper.InvokeAsync(() =>
        {
            if (_disposed || ct.IsCancellationRequested)
                return;

            ApplyFilterCore();
        });
    }

    private void ApplyFilterCore()
    {
        IEnumerable<GogPickerGameEntry> query = _allEntries;

        if (OnlyNewInNode)
            query = query.Where(entry => !entry.ExistsInTargetNode);

        if (SelectedCollectionFilter is { OwnedAndBundlesOnly: true })
            query = query.Where(entry => entry.Game.Availability.HasFlag(StoreGameAvailability.Owned) ||
                                         entry.Game.Availability.HasFlag(StoreGameAvailability.UnclaimedBundle));
        else if (SelectedCollectionFilter?.CollectionId is { } collectionId)
            query = query.Where(entry => entry.Game.Collections.Any(collection => collection.Id == collectionId));

        var filter = SearchText?.Trim();
        if (!string.IsNullOrWhiteSpace(filter))
        {
            var normalized = filter.ToUpperInvariant();
            query = query.Where(entry => entry.Matches(normalized));
        }

        FilteredGames.ReplaceAll(query);
        OnPropertyChanged(nameof(FilteredCount));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(CounterText));
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        foreach (var entry in _allEntries)
            entry.SelectionChanged -= OnEntrySelectionChanged;

        if (_filterCts != null)
        {
            _filterCts.Cancel();
            _filterCts.Dispose();
            _filterCts = null;
        }
    }

}

public sealed record StoreCollectionFilterOption(long? CollectionId, string Label)
{
    internal bool OwnedAndBundlesOnly { get; init; }
}

public partial class GogPickerGameEntry : ObservableObject
{
    private readonly string _searchIndex;
    private readonly string _providerDisplayName;

    public StoreGameRecord Game { get; }
    public string StoreGameId => Game.StoreGameId;
    public string SortTitle => string.IsNullOrWhiteSpace(Game.Title)
        ? $"{_providerDisplayName} {StoreGameId}"
        : Game.Title;
    public string DisplayTitle => SortTitle;
    public string IdentityDetail { get; }
    public bool HasIdentityDetail => IdentityDetail.Length > 0;
    public string Platform => string.IsNullOrWhiteSpace(Game.Platform) ? "-" : Game.Platform!;
    public bool ExistsInTargetNode { get; }
    public bool IsSelectionEnabled => !ExistsInTargetNode;
    public int ExistingUsageCount { get; }
    public string StatusText { get; }
    public string AvailabilityText { get; }
    public bool HasAvailability => AvailabilityText.Length > 0;
    public bool CanOpenStorePage => Game.ProviderId == StoreProviderIds.Itch && Game.StorePage != null;
    public string OpenStorePageText => Text("Itch.Picker.OpenPage", "Open on itch.io");
    public IRelayCommand OpenStorePageCommand { get; }

    [ObservableProperty]
    private bool _isSelected;

    public event Action<GogPickerGameEntry>? SelectionChanged;

    public GogPickerGameEntry(
        StoreGameRecord game,
        bool existsInTargetNode,
        int existingUsageCount,
        string statusAlreadyInNode,
        string statusLinkedFormat,
        string statusNew,
        string providerDisplayName, bool showTechnicalIds = true)
    {
        Game = game;
        _providerDisplayName = providerDisplayName;
        IdentityDetail = showTechnicalIds ? game.StoreGameId : game.StorePage is { } page
            ? page.Host + page.AbsolutePath : game.Version ?? "";
        ExistsInTargetNode = existsInTargetNode;
        ExistingUsageCount = Math.Max(0, existingUsageCount);

        StatusText = existsInTargetNode
            ? statusAlreadyInNode
            : ExistingUsageCount > 0
                ? string.Format(CultureInfo.CurrentCulture, statusLinkedFormat, ExistingUsageCount)
                : statusNew;

        var availability = game.Availability;
        var labels = new List<string>();
        if (availability.HasFlag(StoreGameAvailability.Owned))
            labels.Add(Text("Itch.Availability.Owned", "Owned or claimed"));
        if (availability.HasFlag(StoreGameAvailability.UnclaimedBundle))
            labels.Add(Text("Itch.Availability.Bundle", "Bundle · unclaimed"));
        if (availability.HasFlag(StoreGameAvailability.Free))
            labels.Add(Text("Itch.Availability.Free", "Listed as free"));
        if (availability.HasFlag(StoreGameAvailability.InCollection))
        {
            labels.Add(game.Collections.Count > 0 ? string.Join(", ", game.Collections.Select(collection => collection.Title))
                : Text("Itch.Availability.Collection", "In a collection"));
            if (availability == StoreGameAvailability.InCollection)
                labels.Add(Text("Itch.Collections.NoKey", "No download key found"));
        }
        AvailabilityText = string.Join(" · ", labels);
        OpenStorePageCommand = new AsyncRelayCommand(async () =>
        {
            if (Game.StorePage is { } uri)
                await SystemBrowserLauncher.TryOpenQuietlyAsync(uri, CancellationToken.None);
        }, () => CanOpenStorePage);
        _searchIndex = $"{DisplayTitle}\n{StoreGameId}\n{Platform}\n{AvailabilityText}\n{IdentityDetail}".ToUpperInvariant();
    }

    public bool Matches(string normalizedFilter)
    {
        if (string.IsNullOrWhiteSpace(normalizedFilter))
            return true;

        return _searchIndex.Contains(normalizedFilter, StringComparison.Ordinal);
    }

    private static string Text(string key, string fallback) => Strings.ResourceManager.GetString(key, Strings.Culture) ?? fallback;

    partial void OnIsSelectedChanged(bool value) => SelectionChanged?.Invoke(this);
}
