using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.GameSystems;
using Retromind.Services.Scrapers;

namespace Retromind.ViewModels;

/// <summary>
/// ViewModel handling the manual scraping dialog for a single item.
/// Allows the user to select a scraper service, enter a query, and pick a result.
/// </summary>
public partial class ScrapeDialogViewModel : ViewModelBase, IDisposable
{
    private const int MaxResults = 40;

    private readonly MetadataService _metadataService;
    private readonly MediaItem _targetItem;
    private readonly AppSettings _settings;
    private readonly string? _gameSystemId;
    private readonly string? _gameFilePath;
    private readonly string _initialSearchQuery;

    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _previewEnrichmentCts;
    private Task _previewEnrichmentTask = Task.CompletedTask;
    private readonly HashSet<ScraperSearchResult> _enrichedResults = new();
    private bool _disposed;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private ScraperConfig? _selectedScraper;

    [ObservableProperty]
    private GameSystemSelectionOption? _selectedGameSystem;

    [ObservableProperty]
    private bool _isGameSystemFilterAvailable;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyCommand))]
    private bool _isPreviewBusy;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyCommand))]
    private ScraperSearchResult? _selectedResult;

    public ObservableCollection<ScraperConfig> AvailableScrapers { get; } = new();
    public ObservableCollection<ScrapeMetadataChoice> MetadataChoices { get; } = new();
    public ObservableCollection<ScrapeArtworkChoice> ArtworkChoices { get; } = new();
    public ObservableCollection<GameSystemSelectionOption> AvailableGameSystems { get; } = new();

    // Bulk-update friendly collection (prevents UI stalls when a provider returns many results).
    public RangeObservableCollection<ScraperSearchResult> SearchResults { get; } = new();

    private ScraperImportSettings ImportSettings =>
        _settings.ScraperImport ??= new ScraperImportSettings();

    public string NoCoverText =>
        Strings.ResourceManager.GetString("Metadata.NoCover", Strings.Culture) ?? "No cover";
    public string MetadataSelectionTitle => T("ScrapeDialog.MetadataSelectionTitle", "Select metadata");
    public string MetadataSelectionHint => T(
        "ScrapeDialog.MetadataSelectionHint",
        "Select each value you want to copy. Existing values are only changed when selected.");
    public string ExistingValueText => T("ScrapeDialog.ExistingValue", "Existing");
    public string ScraperValueText => T("ScrapeDialog.ScraperValue", "Scraper");
    public string ArtworkSelectionTitle => T("ScrapeDialog.ArtworkSelectionTitle", "Add media");
    public string ArtworkSelectionHint => T(
        "ScrapeDialog.ArtworkSelectionHint",
        "Selected media is added as another variant. Existing media is never replaced.");
    public string SelectAllText => T("ScrapeDialog.SelectAll", "Select all");
    public string GameSystemFilterText => T("ScrapeDialog.GameSystemFilter", "System");
    public string AllGameSystemsText => T("ScrapeDialog.AllGameSystems", "All systems");
    public string ClearSelectionText => T("ScrapeDialog.ClearSelection", "Clear selection");

    public IAsyncRelayCommand SearchCommand { get; }
    public IAsyncRelayCommand ApplyCommand { get; }
    public IRelayCommand SelectAllMetadataCommand { get; }
    public IRelayCommand ClearMetadataSelectionCommand { get; }
    public IRelayCommand SelectAllArtworkCommand { get; }
    public IRelayCommand ClearArtworkSelectionCommand { get; }

    public event Func<ScraperSearchResult, Task>? OnResultSelectedAsync;

    public ScrapeDialogViewModel(
        MediaItem item,
        AppSettings settings,
        MetadataService metadataService,
        string? gameSystemId = null,
        string? gameFilePath = null)
    {
        _targetItem = item ?? throw new ArgumentNullException(nameof(item));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _metadataService = metadataService ?? throw new ArgumentNullException(nameof(metadataService));
        _gameSystemId = gameSystemId;
        _gameFilePath = gameFilePath;
        _initialSearchQuery = (_targetItem.Title ?? string.Empty).Trim();

        SearchCommand = new AsyncRelayCommand(SearchAsync);
        ApplyCommand = new AsyncRelayCommand(ApplyAsync, () => SelectedResult != null && !IsPreviewBusy);
        SelectAllMetadataCommand = new RelayCommand(
            () => SetMetadataSelection(true),
            () => MetadataChoices.Count > 0);
        ClearMetadataSelectionCommand = new RelayCommand(
            () => SetMetadataSelection(false),
            () => MetadataChoices.Count > 0);
        SelectAllArtworkCommand = new RelayCommand(
            () => SetArtworkSelection(true),
            () => ArtworkChoices.Count > 0);
        ClearArtworkSelectionCommand = new RelayCommand(
            () => SetArtworkSelection(false),
            () => ArtworkChoices.Count > 0);

        // Selecting the initial scraper triggers command-state updates, so all
        // commands must exist before InitializeData assigns SelectedScraper.
        InitializeData();
    }

    private void InitializeData()
    {
        SearchQuery = _targetItem.Title ?? string.Empty;

        AvailableScrapers.Clear();
        foreach (var s in _settings.Scrapers.Where(s => s.Type != ScraperType.None && s.Type != ScraperType.EmuMovies))
            AvailableScrapers.Add(s);

        SelectedScraper = AvailableScrapers.Count > 0 ? AvailableScrapers[0] : null;
    }

    private void RebuildGameSystemFilter()
    {
        AvailableGameSystems.Clear();

        if (SelectedScraper == null ||
            _metadataService.GetProvider(SelectedScraper.Id)
                is not IGameSystemMetadataProvider systemProvider)
        {
            SelectedGameSystem = null;
            IsGameSystemFilterAvailable = false;
            return;
        }

        AvailableGameSystems.Add(new GameSystemSelectionOption(
            null,
            AllGameSystemsText));

        foreach (var system in GameSystemCatalog.All)
        {
            if (systemProvider.SupportsGameSystem(system.Id))
            {
                AvailableGameSystems.Add(new GameSystemSelectionOption(
                    system.Id,
                    system.DisplayName));
            }
        }

        SelectedGameSystem = GameSystemSelectionOption.Find(AvailableGameSystems, _gameSystemId);
        IsGameSystemFilterAvailable = AvailableGameSystems.Count > 1 || _gameSystemId != null;
        if (SelectedGameSystem == null)
            StatusMessage = UnsupportedSystemMessage();
    }

    private async Task SearchAsync()
    {
        if (_disposed)
            return;

        var selectedScraper = SelectedScraper;
        if (selectedScraper == null || string.IsNullOrWhiteSpace(SearchQuery))
            return;

        if (IsGameSystemFilterAvailable && SelectedGameSystem == null)
        {
            StatusMessage = UnsupportedSystemMessage();
            return;
        }

        var query = SearchQuery;
        var systemId = SelectedGameSystem?.Id;
        var gameFilePath = string.Equals(query.Trim(), _initialSearchQuery, StringComparison.Ordinal)
            ? _gameFilePath : null;

        // Cancel previous search (avoid out-of-order results + unnecessary traffic).
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = new CancellationTokenSource();
        var token = _searchCts.Token;

        IsBusy = true;
        ClearSearchResultState();

        try
        {
            var provider = await _metadataService.GetProviderAsync(selectedScraper.Id, token);
            if (provider == null)
            {
                StatusMessage = Strings.Metadata_Error_ProviderNotAvailable;
                return;
            }

            var lookup = await GameMetadataLookupHelper.SearchAsync(
                provider,
                query,
                systemId,
                gameFilePath,
                token,
                allowTitleAlternatives: true);
            var results = lookup.Results;

            token.ThrowIfCancellationRequested();

            if (results.Count == 0)
            {
                StatusMessage = Strings.Metadata_Search_NoResults;
                return;
            }

            var limited = results.Take(MaxResults).ToList();
            if (provider is IMetadataSearchPreviewEnricher previewEnricher)
                await previewEnricher.EnrichPreviewsAsync(limited, token);

            token.ThrowIfCancellationRequested();
            await UiThreadHelper.InvokeAsync(() => SearchResults.ReplaceAll(limited));
            if (!lookup.IsExactMatch && !string.Equals(query.Trim(), lookup.SearchTitle, StringComparison.Ordinal))
            {
                StatusMessage = string.Format(T("ScrapeDialog.QueryUsed", "Results for “{0}”."), lookup.SearchTitle);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Expected when the user searches again quickly; keep UI quiet.
        }
        catch (OperationCanceledException)
        {
            StatusMessage = T(
                "Metadata.Search.TimedOut",
                "The search timed out. Please try again.");
        }
        catch (Exception ex)
        {
            StatusMessage = string.Format(Strings.Metadata_Search_FailedFormat, ex.Message);
        }
        finally
        {
            IsBusy = false;
            if (_disposed)
            {
                _searchCts?.Dispose();
                _searchCts = null;
            }
        }
    }

    private string UnsupportedSystemMessage() =>
        string.Format(T("ScrapeDialog.UnsupportedGameSystem",
            "This provider does not support “{0}”. Choose a system or select All systems."),
            GameSystemCatalog.Find(_gameSystemId)?.DisplayName ?? _gameSystemId);

    partial void OnSelectedGameSystemChanged(GameSystemSelectionOption? value)
    {
        _searchCts?.Cancel();
        ClearSearchResultState();
    }

    private void ClearSearchResultState()
    {
        SearchResults.Clear();
        SelectedResult = null;
        MetadataChoices.Clear();
        ArtworkChoices.Clear();
        RefreshChoiceCommandStates();
        _enrichedResults.Clear();
        StatusMessage = string.Empty;
    }

    partial void OnSelectedScraperChanged(ScraperConfig? value)
    {
        _searchCts?.Cancel();
        CancelPreviewEnrichment();
        ClearSearchResultState();
        IsPreviewBusy = false;
        RebuildGameSystemFilter();
    }

    partial void OnSelectedResultChanged(ScraperSearchResult? value)
    {
        CancelPreviewEnrichment();
        IsPreviewBusy = false;
        RebuildImportChoices(value);

        if (_disposed ||
            value == null ||
            SelectedScraper == null ||
            _enrichedResults.Contains(value))
        {
            return;
        }

        if (_metadataService.GetProvider(SelectedScraper.Id) is not IMetadataResultEnricher)
            return;

        StatusMessage = string.Empty;
        var cts = new CancellationTokenSource();
        _previewEnrichmentCts = cts;
        IsPreviewBusy = true;
        _previewEnrichmentTask = EnrichSelectedPreviewAsync(value, SelectedScraper.Id, cts);
    }

    private async Task EnrichSelectedPreviewAsync(
        ScraperSearchResult result,
        string scraperId,
        CancellationTokenSource cts)
    {
        try
        {
            var provider = await _metadataService.GetProviderAsync(scraperId, cts.Token);
            if (provider is not IMetadataResultEnricher enricher)
                return;

            await enricher.EnrichAsync(result, cts.Token);
            cts.Token.ThrowIfCancellationRequested();

            if (!_disposed &&
                ReferenceEquals(_previewEnrichmentCts, cts) &&
                ReferenceEquals(SelectedResult, result) &&
                string.Equals(SelectedScraper?.Id, scraperId, StringComparison.Ordinal))
            {
                _enrichedResults.Add(result);

                // ScraperSearchResult is a lightweight DTO rather than an observable
                // model. Notify the parent binding so nested image URLs are reevaluated.
                OnPropertyChanged(nameof(SelectedResult));
                RebuildImportChoices(result);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when the user quickly selects another result.
        }
        catch (Exception ex)
        {
            if (!_disposed && ReferenceEquals(_previewEnrichmentCts, cts))
                StatusMessage = string.Format(Strings.Metadata_Search_FailedFormat, ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_previewEnrichmentCts, cts))
            {
                _previewEnrichmentCts = null;
                IsPreviewBusy = false;
            }

            cts.Dispose();
        }
    }

    private void CancelPreviewEnrichment()
    {
        var cts = _previewEnrichmentCts;
        _previewEnrichmentCts = null;
        cts?.Cancel();
    }

    private async Task StopPreviewEnrichmentAsync()
    {
        var pendingTask = _previewEnrichmentTask;
        CancelPreviewEnrichment();

        try
        {
            await pendingTask;
        }
        catch (OperationCanceledException)
        {
            // Expected while switching from preview loading to apply.
        }
        finally
        {
            _previewEnrichmentTask = Task.CompletedTask;
            IsPreviewBusy = false;
        }
    }

    private async Task ApplyAsync()
    {
        if (_disposed || SelectedResult == null)
            return;

        var handler = OnResultSelectedAsync;
        if (handler == null)
            return;

        IsBusy = true;
        StatusMessage = string.Empty;

        try
        {
            var selectedResult = SelectedResult;
            await StopPreviewEnrichmentAsync();

            if (SelectedScraper != null)
            {
                var provider = await _metadataService.GetProviderAsync(SelectedScraper.Id);
                if (provider is IMetadataResultEnricher enricher &&
                    !_enrichedResults.Contains(selectedResult))
                {
                    await enricher.EnrichAsync(selectedResult);
                    _enrichedResults.Add(selectedResult);
                    RebuildImportChoices(selectedResult);
                }
            }

            var filteredResult = BuildSelectedResult(selectedResult);
            foreach (var subscriber in handler.GetInvocationList())
            {
                if (subscriber is Func<ScraperSearchResult, Task> callback)
                    await callback(filteredResult);
            }
        }
        catch (OperationCanceledException)
        {
            // The dialog is closing or a provider operation was cancelled.
        }
        catch (Exception ex)
        {
            StatusMessage = string.Format(T("ScrapeDialog.ApplyFailedFormat", "Import failed: {0}"), ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void RebuildImportChoices(ScraperSearchResult? result)
    {
        MetadataChoices.Clear();
        ArtworkChoices.Clear();

        if (result == null)
        {
            RefreshChoiceCommandStates();
            return;
        }

        var settings = ImportSettings;
        AddStringChoice(ScrapeMetadataField.Description, T("Common.Description", "Description"), _targetItem.Description, result.Description, settings.ImportDescription, StringComparison.Ordinal);
        AddDateChoice(T("Common.ReleaseDate", "Release date"), _targetItem.ReleaseDate, result.ReleaseDate, settings.ImportReleaseDate);
        AddRatingChoice(T("Common.Rating", "Rating"), _targetItem.Rating, result.Rating, settings.ImportRating);
        AddStringChoice(ScrapeMetadataField.Developer, T("Common.Developer", "Developer"), _targetItem.Developer, result.Developer, settings.ImportDeveloper);
        AddStringChoice(ScrapeMetadataField.Genre, T("Common.Genre", "Genre"), _targetItem.Genre, result.Genre, settings.ImportGenre);
        AddStringChoice(ScrapeMetadataField.Platform, T("Common.Platform", "Platform"), _targetItem.Platform, result.Platform, settings.ImportPlatform);
        AddStringChoice(ScrapeMetadataField.Publisher, T("Common.Publisher", "Publisher"), _targetItem.Publisher, result.Publisher, settings.ImportPublisher);
        AddStringChoice(ScrapeMetadataField.Series, T("Common.Series", "Series"), _targetItem.Series, result.Series, settings.ImportSeries);
        AddStringChoice(ScrapeMetadataField.ReleaseType, T("Common.ReleaseType", "Release type"), _targetItem.ReleaseType, result.ReleaseType, settings.ImportReleaseType);
        AddStringChoice(ScrapeMetadataField.SortTitle, T("Common.SortTitle", "Sort title"), _targetItem.SortTitle, result.SortTitle, settings.ImportSortTitle);
        AddStringChoice(ScrapeMetadataField.PlayMode, T("Common.PlayMode", "Play mode"), _targetItem.PlayMode, result.PlayMode, settings.ImportPlayMode);
        AddStringChoice(ScrapeMetadataField.MaxPlayers, T("Common.MaxPlayers", "Max players"), _targetItem.MaxPlayers, result.MaxPlayers, settings.ImportMaxPlayers);
        AddStringChoice(ScrapeMetadataField.Source, T("Common.Source", "Source"), _targetItem.Source, result.Source, settings.ImportSource);

        foreach (var pair in result.VisibleCustomFields)
        {
            _targetItem.CustomFields.TryGetValue(pair.Key, out var current);
            AddStringChoice(
                ScrapeMetadataField.CustomField,
                $"{T("Common.CustomFields", "Custom fields")}: {pair.Key}",
                current,
                pair.Value,
                settings.ImportCustomFields,
                StringComparison.Ordinal,
                pair.Key);
        }

        AddArtworkChoice(AssetType.Cover, T("Button.Cover", "Cover"), result.CoverUrl, settings.ImportCover);
        AddArtworkChoice(AssetType.Wallpaper, T("NodeSettings_ArtworkWallpaperLabel", "Wallpaper"), result.WallpaperUrl, settings.ImportWallpaper);
        AddArtworkChoice(AssetType.Screenshot, T("Button.Screenshot", "Screenshot"), result.ScreenshotUrl, settings.ImportScreenshot);
        AddArtworkChoice(AssetType.Logo, T("Button.Logo", "Logo"), result.LogoUrl, settings.ImportLogo);
        AddArtworkChoice(AssetType.Video, T("NodeSettings_ArtworkVideoLabel", "Video"), result.VideoUrl, settings.ImportVideo);
        AddArtworkChoice(AssetType.Marquee, T("NodeSettings_ArtworkMarqueeLabel", "Marquee"), result.MarqueeUrl, settings.ImportMarquee);
        AddArtworkChoice(AssetType.Bezel, T("Button.Bezel", "Bezel"), result.BezelUrl, settings.ImportBezel);
        AddArtworkChoice(AssetType.ControlPanel, T("Button.ControlPanel", "Control panel"), result.ControlPanelUrl, settings.ImportControlPanel);
        foreach (var document in result.Documents)
        {
            ArtworkChoices.Add(new ScrapeArtworkChoice(
                AssetType.Manual,
                document.GetDisplayLabel(T("ScrapeDialog.Manual", "Manual")),
                document.Url,
                T("ScrapeDialog.DocumentAvailableStatus", "PDF document; no preview. Existing documents are retained; identical files are skipped."),
                settings.ImportManuals,
                document));
        }
        RefreshChoiceCommandStates();
    }

    private void AddStringChoice(
        ScrapeMetadataField field,
        string label,
        string? currentValue,
        string? incomingValue,
        bool enabledByDefault,
        StringComparison comparison = StringComparison.OrdinalIgnoreCase,
        string? customFieldKey = null)
    {
        var incoming = incomingValue?.Trim();
        if (string.IsNullOrWhiteSpace(incoming))
            return;

        var current = currentValue?.Trim();
        if (!string.IsNullOrWhiteSpace(current) && string.Equals(current, incoming, comparison))
            return;

        MetadataChoices.Add(new ScrapeMetadataChoice(
            field,
            label,
            DisplayValue(current),
            incoming,
            ShouldSelectMetadataByDefault(enabledByDefault, !string.IsNullOrWhiteSpace(current)),
            customFieldKey));
    }

    private void AddDateChoice(
        string label,
        DateTime? currentValue,
        DateTime? incomingValue,
        bool enabledByDefault)
    {
        if (!incomingValue.HasValue)
            return;

        var incoming = incomingValue.Value.Date;
        var current = currentValue?.Date;
        if (current == incoming)
            return;

        MetadataChoices.Add(new ScrapeMetadataChoice(
            ScrapeMetadataField.ReleaseDate,
            label,
            current?.ToString("yyyy-MM-dd") ?? DisplayValue(null),
            incoming.ToString("yyyy-MM-dd"),
            ShouldSelectMetadataByDefault(enabledByDefault, current.HasValue)));
    }

    private void AddRatingChoice(
        string label,
        double currentValue,
        double? incomingValue,
        bool enabledByDefault)
    {
        if (!incomingValue.HasValue)
            return;

        var incoming = Math.Clamp(incomingValue.Value, 0d, 100d);
        var hasCurrent = currentValue > 0d;
        if (hasCurrent && Math.Abs(currentValue - incoming) < 0.0001d)
            return;

        MetadataChoices.Add(new ScrapeMetadataChoice(
            ScrapeMetadataField.Rating,
            label,
            hasCurrent ? currentValue.ToString("0.##") : DisplayValue(null),
            incoming.ToString("0.##"),
            ShouldSelectMetadataByDefault(enabledByDefault, hasCurrent)));
    }

    private bool ShouldSelectMetadataByDefault(bool enabledByDefault, bool hasExistingValue)
    {
        if (!enabledByDefault)
            return false;

        return !hasExistingValue ||
               ImportSettings.ExistingDataMode == ScraperExistingDataMode.OverwriteAlways;
    }

    private void AddArtworkChoice(AssetType type, string label, string? url, bool enabledByDefault)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;

        var hasExisting = _targetItem.Assets.Any(asset => asset.Type == type);
        var status = hasExisting
            ? T("ScrapeDialog.ArtworkExistingStatus", "Existing media is retained; this file will be added.")
            : T("ScrapeDialog.ArtworkMissingStatus", "No media of this type exists yet.");

        if (type == AssetType.Video)
        {
            var videoStatus = T(
                "ScrapeDialog.VideoAvailableStatus",
                "A video is available from the scraper; video previews are not displayed.");

            status = $"{videoStatus} {status}";
        }

        ArtworkChoices.Add(new ScrapeArtworkChoice(
            type,
            label,
            url,
            status,
            enabledByDefault && (!hasExisting || ImportSettings.AppendAssetsDuringBulkScrape)));
    }

    private static string DisplayValue(string? value)
        => string.IsNullOrWhiteSpace(value) ? "—" : value;

    private void SetMetadataSelection(bool selected)
    {
        foreach (var choice in MetadataChoices)
            choice.IsSelected = selected;
    }

    private void SetArtworkSelection(bool selected)
    {
        foreach (var choice in ArtworkChoices)
            choice.IsSelected = selected;
    }

    private void RefreshChoiceCommandStates()
    {
        SelectAllMetadataCommand.NotifyCanExecuteChanged();
        ClearMetadataSelectionCommand.NotifyCanExecuteChanged();
        SelectAllArtworkCommand.NotifyCanExecuteChanged();
        ClearArtworkSelectionCommand.NotifyCanExecuteChanged();
    }

    private ScraperSearchResult BuildSelectedResult(ScraperSearchResult source)
    {
        var selectedFields = MetadataChoices
            .Where(choice => choice.IsSelected)
            .ToList();

        bool IsSelected(ScrapeMetadataField field)
            => selectedFields.Any(choice => choice.Field == field);

        var selectedArtwork = ArtworkChoices
            .Where(choice => choice.IsSelected)
            .Select(choice => choice.Type)
            .ToHashSet();

        var customFields = selectedFields
            .Where(choice => choice.Field == ScrapeMetadataField.CustomField &&
                             !string.IsNullOrWhiteSpace(choice.CustomFieldKey))
            .ToDictionary(
                choice => choice.CustomFieldKey!,
                choice => source.CustomFields[choice.CustomFieldKey!],
                StringComparer.Ordinal);

        return new ScraperSearchResult
        {
            Id = source.Id,
            Title = source.Title,
            DisplayTitle = source.DisplayTitle,
            Description = IsSelected(ScrapeMetadataField.Description) ? source.Description : string.Empty,
            ReleaseDate = IsSelected(ScrapeMetadataField.ReleaseDate) ? source.ReleaseDate : null,
            Rating = IsSelected(ScrapeMetadataField.Rating) ? source.Rating : null,
            Developer = IsSelected(ScrapeMetadataField.Developer) ? source.Developer : null,
            Genre = IsSelected(ScrapeMetadataField.Genre) ? source.Genre : null,
            Platform = IsSelected(ScrapeMetadataField.Platform) ? source.Platform : null,
            Publisher = IsSelected(ScrapeMetadataField.Publisher) ? source.Publisher : null,
            Series = IsSelected(ScrapeMetadataField.Series) ? source.Series : null,
            ReleaseType = IsSelected(ScrapeMetadataField.ReleaseType) ? source.ReleaseType : null,
            SortTitle = IsSelected(ScrapeMetadataField.SortTitle) ? source.SortTitle : null,
            PlayMode = IsSelected(ScrapeMetadataField.PlayMode) ? source.PlayMode : null,
            MaxPlayers = IsSelected(ScrapeMetadataField.MaxPlayers) ? source.MaxPlayers : null,
            Source = IsSelected(ScrapeMetadataField.Source) ? source.Source : string.Empty,
            CustomFields = customFields,
            Documents = ArtworkChoices
                .Where(choice => choice.IsSelected && choice.Document != null)
                .Select(choice => choice.Document!)
                .ToList(),
            CoverUrl = selectedArtwork.Contains(AssetType.Cover) ? source.CoverUrl : null,
            WallpaperUrl = selectedArtwork.Contains(AssetType.Wallpaper) ? source.WallpaperUrl : null,
            ScreenshotUrl = selectedArtwork.Contains(AssetType.Screenshot) ? source.ScreenshotUrl : null,
            LogoUrl = selectedArtwork.Contains(AssetType.Logo) ? source.LogoUrl : null,
            VideoUrl = selectedArtwork.Contains(AssetType.Video) ? source.VideoUrl : null,
            MarqueeUrl = selectedArtwork.Contains(AssetType.Marquee) ? source.MarqueeUrl : null,
            BezelUrl = selectedArtwork.Contains(AssetType.Bezel) ? source.BezelUrl : null,
            ControlPanelUrl = selectedArtwork.Contains(AssetType.ControlPanel) ? source.ControlPanelUrl : null
        };
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        CancelPreviewEnrichment();

        if (_searchCts != null)
        {
            _searchCts.Cancel();
            if (!IsBusy)
            {
                _searchCts.Dispose();
                _searchCts = null;
            }
        }
    }
}
