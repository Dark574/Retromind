using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using Retromind.Helpers;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;
using CommunityToolkit.Mvvm.Input;
using Retromind.Services.LocalArchive;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private Func<IReadOnlyList<LocalArchiveGameChoice>>? _libraryGameChoiceProvider;
    private IReadOnlyList<LocalArchiveGameChoice>? _libraryGameChoices;
    private IReadOnlyDictionary<LocalArchiveGameKey, LocalArchiveGameChoice>? _gameLinkChoices;
    private ILookup<LocalArchiveGameKey, LocalArchivePackageRow> _linkedPackages =
        Array.Empty<LocalArchivePackageRow>().ToLookup(row => row.GameLink!.Key);
    private ILookup<LocalArchiveGameKey, LocalArchiveGameKey> _derivedArchiveLinks =
        Array.Empty<LocalArchiveGameKey>().ToLookup(key => key);
    private IReadOnlyDictionary<string, string> _itchLinkProducts = new Dictionary<string, string>();
    private Services.Stores.Gog.GogArchiveOverview? _linkGogOverview;
    private IReadOnlyList<ItchArchivePackageRow>? _linkItchPackages;
    private LocalArchiveCatalog? _linkLocalCatalog;
    private (bool Gog, bool Itch, bool Local) _linkConnections;

    public IRelayCommand<LocalArchivePackageRow> OpenLinkedLocalPackage { get; private set; } = null!;
    public string SelectedLocalGameLink
    {
        get
        {
            var link = SelectedLocalPackage?.GameLink;
            if (link is { IsValid: true } && DisplayItchLink(link.Key) is { } display)
                link = LocalArchiveGameLink.TryCreate(display.Kind, display.Archive, display.Id, link.TitleHint);
            return LocalArchiveGameChoices.Describe(link, link is { IsValid: true } ? GetGameLinkChoices() : null);
        }
    }
    public IReadOnlyList<LocalArchivePackageRow> LinkedLocalPackages => SelectedGameArchiveRow is { } row &&
        ArchiveGameKey(row.Key) is { } target
        ? _linkedPackages[target].Concat(_derivedArchiveLinks[target].SelectMany(key => _linkedPackages[key]))
            .Where(package => target.Kind != LocalArchiveGameKind.Local ||
            package.Key.Product.ToString("N") != target.Id).ToArray() : [];
    public bool HasLinkedLocalPackages => LinkedLocalPackages.Count != 0;

    internal void ConfigureGameLinks(Func<IReadOnlyList<LocalArchiveGameChoice>> libraryChoices)
    {
        _libraryGameChoiceProvider = libraryChoices;
        RefreshLibraryGameLinks();
        OpenLinkedLocalPackage = new RelayCommand<LocalArchivePackageRow>(package =>
        {
            if (_disposed || IsTargetLocked || package == null || !_localProducts.TryGetValue(package.Key.Product, out var product)) return;
            var target = new GameArchiveProductKey(GameArchiveSource.Local, package.Key.Product.ToString("N"));
            if (!GameArchiveRows.Any(row => row.Key == target && row.LocalPackages.Any(part => part.Key == package.Key)))
            {
                if (!IncludesSource(GameArchiveSource.Local)) SetProperty(ref _archiveSourceFilter, null, nameof(ArchiveSourceFilter));
                var search = TitleSearch.Trim();
                if (search.Length != 0 && !product.Product.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase) &&
                    !product.Packages.Any(part => part.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase)))
                    SetProperty(ref _titleSearch, "", nameof(TitleSearch));
                if (StatusFilter?.Key != null) SetProperty(ref _statusFilter, null, nameof(StatusFilter));
                if (CleanupFilter?.Key != null) SetProperty(ref _cleanupFilter, null, nameof(CleanupFilter));
                var state = _localConnected ? product.LocalState : GameArchiveLocalState.Unavailable;
                if (LocalStatusFilter?.Key is { } local && local != state.ToString())
                    SetProperty(ref _localStatusFilter, null, nameof(LocalStatusFilter));
                if (PlatformFilter?.Key is { } platform && platform != package.Platform)
                    SetProperty(ref _platformFilter, null, nameof(PlatformFilter));
                if (LanguageFilter?.Key is { } language && !string.Equals(language, package.RawLanguage, StringComparison.OrdinalIgnoreCase))
                    SetProperty(ref _languageFilter, null, nameof(LanguageFilter));
                FilterOverview();
            }
            RebuildGameArchiveRows(target, package.Key.Package);
        }, package => !_disposed && !IsTargetLocked && package != null && _localProducts.ContainsKey(package.Key.Product));
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(IsTargetLocked)) OpenLinkedLocalPackage.NotifyCanExecuteChanged();
        };
    }

    internal void RefreshLibraryGameLinks()
    {
        if (_disposed) return;
        _libraryGameChoices = null;
        RefreshGameLinkIndex(force: true);
        RefreshGameLinkPresentation();
    }

    // The form may have registered another local product during this same dialog.
    // Use its latest manifest for local choices, without re-reading other archives.
    internal IReadOnlyList<LocalArchiveGameChoice> GameLinkChoices(LocalArchiveManifest? local)
    {
        RefreshGameLinkIndex();
        return GetGameLinkChoices().Values.Where(choice => choice.Link.Key.Kind != LocalArchiveGameKind.Local)
            .Concat(LocalArchiveGameChoices.Local(local)).ToArray();
    }

    internal LocalArchiveGameLink? SuggestLocalGameLink(LocalArchiveSelection selection)
    {
        if (selection.Transfer is not { Kind: LocalTransferKind.Gog } source ||
            !ShowArchiveTable || _overview?.Manifest is not { Status: GogArchiveManifestStatus.Ready } manifest ||
            manifest.ArchiveId != source.ArchiveId || manifest.DirectoryIdentity != source.Identity ||
            !FileSystemPathIdentity.Equals(manifest.Root, source.Root) ||
            !Guid.TryParseExact(manifest.ArchiveId, "N", out var archive))
            return null;
        var relative = Path.GetRelativePath(source.Root, selection.Entry.Path);
        var directory = RelativeParent(relative);
        var scopes = manifest.Assignments.Where(assignment =>
            GogArchiveManifestStore.ContainsDirectory(assignment.RelativePath, directory)).ToArray();
        if (scopes.Length == 0) return null;
        var nearest = scopes.Max(ScopeLength);
        var matched = scopes.Where(assignment => ScopeLength(assignment) == nearest).ToArray();
        if (matched.Length != 1) return null;
        var key = new LocalArchiveGameKey(LocalArchiveGameKind.Gog, archive, matched[0].ProductId);
        return GetGameLinkChoices().GetValueOrDefault(key)?.Link;

        static int ScopeLength(GogArchiveAssignment assignment) => assignment.RelativePath == "." ? 0 : assignment.RelativePath.Length;
    }

    private LocalArchiveGameKey? ArchiveGameKey(GameArchiveProductKey key)
    {
        var kind = key.Source switch
        {
            GameArchiveSource.Gog => LocalArchiveGameKind.Gog,
            GameArchiveSource.Itch => LocalArchiveGameKind.Itch,
            _ => LocalArchiveGameKind.Local
        };
        Guid? archive = key.Source switch
        {
            GameArchiveSource.Gog when ShowArchiveTable && Guid.TryParseExact(_overview?.Manifest.ArchiveId, "N", out var id) => id,
            GameArchiveSource.Itch when _itchConnected => _itchTarget.Id,
            GameArchiveSource.Local when _localConnected => _localCatalog?.Manifest.Archive,
            _ => null
        };
        return archive is { } confirmed ? new(kind, confirmed, key.Id) : null;
    }

    private void RefreshGameLinkIndex(bool force = false)
    {
        var connections = (ShowArchiveTable, _itchConnected, _localConnected);
        var localChanged = !ReferenceEquals(_linkLocalCatalog, _localCatalog);
        if (!force && connections == _linkConnections && !localChanged &&
            ReferenceEquals(_linkGogOverview, _overview) && ReferenceEquals(_linkItchPackages, _itchPackages))
            return;

        var itchChanged = _itchConnected != _linkConnections.Itch || !ReferenceEquals(_linkItchPackages, _itchPackages);
        if (itchChanged)
            _itchLinkProducts = _itchConnected ? _itchPackages.Where(package => ItchArchiveMetadata.IsLocalProduct(package.Entry.ProductKey))
                .GroupBy(package => package.Entry.ProductKey, StringComparer.Ordinal)
                .Select(group => (group.Key, Products: group.Select(package => package.Key.Product.Id).Distinct().Take(2).ToArray()))
                .Where(group => group.Products.Length == 1).ToDictionary(group => group.Key, group => group.Products[0], StringComparer.Ordinal)
                : new Dictionary<string, string>();

        if (localChanged)
        {
            _linkedPackages = _localProducts.Values.SelectMany(product => product.Packages)
                .Where(package => package.GameLink is { IsValid: true })
                .ToLookup(package => package.GameLink!.Key);
        }
        if (force || localChanged || itchChanged || connections != _linkConnections ||
            _linkGogOverview?.Manifest.ArchiveId != _overview?.Manifest.ArchiveId)
        {
            var library = _linkedPackages.Any(group => group.Key.Kind == LocalArchiveGameKind.Library)
                ? _libraryGameChoices ??= _libraryGameChoiceProvider?.Invoke() ?? []
                : [];
            var libraryLinks = library.Where(choice => choice.ArchiveProduct != null && _linkedPackages.Contains(choice.Link.Key))
                .Select(choice => (Original: choice.Link.Key, Archive: ArchiveGameKey(choice.ArchiveProduct!.Value)))
                .Where(link => link.Archive != null)
                .Select(link => (link.Original, Display: DisplayItchLink(link.Archive!.Value) ?? link.Archive.Value));
            var itchLinks = _linkedPackages.Select(group => (Original: group.Key, Display: DisplayItchLink(group.Key)))
                .Where(link => link.Display != null).Select(link => (link.Original, Display: link.Display!.Value));
            _derivedArchiveLinks = libraryLinks.Concat(itchLinks).ToLookup(link => link.Display, link => link.Original);
        }
        _linkLocalCatalog = _localCatalog;
        _linkGogOverview = _overview;
        _linkItchPackages = _itchPackages;
        _linkConnections = connections;

        _gameLinkChoices = null;
    }

    private LocalArchiveGameKey? DisplayItchLink(LocalArchiveGameKey key) =>
        key.Kind == LocalArchiveGameKind.Itch && _itchConnected && key.Archive == _itchTarget.Id &&
        _itchLinkProducts.TryGetValue(key.Id, out var product) && product != key.Id ? key with { Id = product } : null;

    // Only materialize the searchable source choices when a user opens the
    // selector or views a linked package. Ordinary archive filtering uses the inverse index.
    private IReadOnlyDictionary<LocalArchiveGameKey, LocalArchiveGameChoice> GetGameLinkChoices()
    {
        if (_gameLinkChoices != null) return _gameLinkChoices;
        _libraryGameChoices ??= _libraryGameChoiceProvider?.Invoke() ?? [];
        var choices = new List<LocalArchiveGameChoice>(_libraryGameChoices);
        if (ShowArchiveTable && _overview?.Manifest is { } manifest && Guid.TryParseExact(manifest.ArchiveId, "N", out var gog))
        {
            var titles = _overviewProducts.ToDictionary(row => row.Id, row => row.Title, StringComparer.Ordinal);
            choices.AddRange(manifest.Assignments.Select(assignment =>
                LocalArchiveGameChoices.Create(LocalArchiveGameKind.Gog, gog, assignment.ProductId,
                    titles.GetValueOrDefault(assignment.ProductId) ?? assignment.ProductTitle ?? assignment.RelativePath,
                    assignment.RelativePath)).OfType<LocalArchiveGameChoice>());
        }
        if (_itchConnected && _itchTarget.Id is { } itch)
            choices.AddRange(_itchPackages.DistinctBy(package => package.Key.Product).Select(package =>
                LocalArchiveGameChoices.Create(LocalArchiveGameKind.Itch, itch, package.Key.Product.Id,
                    package.Entry.Receipt.Title, package.Entry.Receipt.PackagePath)).OfType<LocalArchiveGameChoice>());
        if (_localConnected)
            choices.AddRange(LocalArchiveGameChoices.Local(_localCatalog?.Manifest));
        return _gameLinkChoices = choices.DistinctBy(choice => choice.Link.Key).ToDictionary(choice => choice.Link.Key);
    }

    private void RefreshGameLinkPresentation()
    {
        OnPropertyChanged(nameof(SelectedLocalGameLink));
        OnPropertyChanged(nameof(LinkedLocalPackages));
        OnPropertyChanged(nameof(HasLinkedLocalPackages));
        OpenLinkedLocalPackage?.NotifyCanExecuteChanged();
    }
}
