using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Resources;
using Retromind.Helpers;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed class GogInstallerPickerViewModel : ViewModelBase, IDisposable
{
    private static readonly TimeSpan SelectionDelay = TimeSpan.FromMilliseconds(160);
    private readonly Func<GogArchiveOfferSnapshot?, string?, CancellationToken, Task<GogArchiveOfferSnapshot?>> _load;
    private readonly Func<GogArchiveOfferSnapshot, GogArchiveUpdatePlan, bool, CancellationToken, Task<QueueResult>> _queue;
    internal sealed record QueueResult(int Added, int Present = 0, int Pending = 0, bool Cancelled = false);
    private readonly Func<GogArchiveOfferSnapshot, CancellationToken, Task<bool>> _isCurrent;
    private readonly Dictionary<string, GogArchiveOfferSnapshot> _loadedOffers = new(StringComparer.Ordinal);
    private GogArchiveOfferSnapshot? _catalog;
    private GogArchiveOfferSnapshot? _offers;
    private (GogArchiveOfferSnapshot Snapshot, HashSet<string> NeedsReview)? _knownComparison;
    private CancellationTokenSource? _loadCts;
    private string? _requestedProductId;
    private bool _refreshingProducts, _disposed;
    private bool _hideArchivedGames;
    private GogArchivePresence _presence = GogArchivePresence.Unavailable;
    private string _search = string.Empty, _status = string.Empty;
    private IReadOnlyList<ProductOption> _products = [];
    private IReadOnlyList<Variant> _variants = [];
    private IReadOnlyList<string> _localInstallers = [];
    private ProductOption? _selectedProduct;
    private Variant? _selectedVariant;

    internal GogInstallerPickerViewModel(
        Func<GogArchiveOfferSnapshot?, string?, CancellationToken, Task<GogArchiveOfferSnapshot?>> load,
        Func<GogArchiveOfferSnapshot, GogArchiveUpdatePlan, CancellationToken, Task<int>> queue,
        Func<GogArchiveOfferSnapshot, CancellationToken, Task<bool>> isCurrent)
        : this(load, async (snapshot, plan, _, ct) => new QueueResult(await queue(snapshot, plan, ct)), isCurrent) { }

    internal GogInstallerPickerViewModel(
        Func<GogArchiveOfferSnapshot?, string?, CancellationToken, Task<GogArchiveOfferSnapshot?>> load,
        Func<GogArchiveOfferSnapshot, GogArchiveUpdatePlan, bool, CancellationToken, Task<QueueResult>> queue,
        Func<GogArchiveOfferSnapshot, CancellationToken, Task<bool>> isCurrent)
    {
        _load = load;
        _queue = queue;
        _isCurrent = isCurrent;
        ReloadCatalog = new RelayCommand(() =>
        {
            _loadedOffers.Clear();
            LoadProduct(SelectedProduct?.Product.Id, null);
        }, () => !_disposed && !Busy);
        Queue = new AsyncRelayCommand(QueueAsync, () => !_disposed && !Busy && _offers != null && SelectedDownload != null);
        OpenGogLibrary = new AsyncRelayCommand(async ct =>
        {
            if (!await SystemBrowserLauncher.TryOpenQuietlyAsync(new Uri("https://www.gog.com/account"), ct))
                Status = GogArchiveStrings.Get("Picker.OpenWebsiteFailed", "Open https://www.gog.com/account in your browser.");
        }, () => !_disposed && !Busy && SelectedProduct != null);
        Cancel = new RelayCommand(() =>
        {
            if (CancelLoad())
            {
                Status = GogArchiveStrings.Get("Cancelled", "Check cancelled.");
                Refresh();
            }
            Queue.Cancel();
        }, () => Busy);
        Queue.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(IAsyncRelayCommand.IsRunning))
            {
                if (!IsQueueing) RefilterProducts();
                Refresh();
            }
        };
    }

    public IRelayCommand ReloadCatalog { get; }
    public IAsyncRelayCommand Queue { get; }
    public IAsyncRelayCommand OpenGogLibrary { get; }
    public IRelayCommand Cancel { get; }
    public bool Busy => _loadCts != null || IsQueueing;
    public bool IsQueueing => Queue.IsRunning;
    internal Task LoadingTask { get; private set; } = Task.CompletedTask;
    public string Search
    {
        get => _search;
        set
        {
            if (SetProperty(ref _search, value ?? string.Empty))
                RefilterProducts();
        }
    }
    public bool HideArchivedGames
    {
        get => _hideArchivedGames;
        set
        {
            if (SetProperty(ref _hideArchivedGames, value))
                RefilterProducts();
        }
    }

    internal void SetInstallerPresence(GogArchivePresence presence)
    {
        if (_disposed || ReferenceEquals(_presence, presence)) return;
        _presence = presence;
        foreach (var variant in Variants)
            variant.RefreshPresence(presence);
        if (!IsQueueing)
            RefilterProducts();
        Refresh();
    }
    internal void ObserveOffer(GogObservedOffer offer)
    {
        if (_disposed || _offers == null || !ReferenceEquals(_offers.Comparison.AccountGeneration, offer.Account))
            return;
        _loadedOffers.Remove(offer.Product.Id);
        if (SelectedProduct?.Product.Id != offer.Product.Id) return;
        foreach (var variant in Variants)
            if (variant.Plan is { } plan && plan.Offer.Platform == offer.Offer.Platform &&
                plan.Offer.Language == offer.Offer.Language &&
                GogArchiveOfferBasis.Revision(plan.ProductId, plan.Offer) != GogArchiveOfferBasis.Revision(plan.ProductId, offer.Offer))
                variant.Invalidate();
        Refresh();
    }

    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string QueueLabel => SelectedDownload?.Kind == GogArchivePlanKind.RestrictedArchiveOffer
        ? GogArchiveStrings.Get("Picker.RestrictedDownload", "Archive with local verification…") : SelectedDownload is { } plan && IsPresent(plan)
        ? GogArchiveStrings.Get("Family.ChooseDlc", "Choose DLCs…") : GogArchiveStrings.DownloadInstaller;
    public string? DownloadRestriction => Busy || SelectedVariant == null ? null : SelectedDownload?.Kind == GogArchivePlanKind.RestrictedArchiveOffer
        ? GogArchiveStrings.Get("Picker.RestrictedExplanation", "GOG has no usable checksum for this offer. Local integrity can be recorded after an explicitly confirmed download.")
        : SelectedDownload != null ? null : SelectedVariant.IsObsolete
            ? GogArchiveStrings.Get("Queue.DestinationUnavailable", "The installer offer needs review.")
            : SelectedVariant.Plan != null ? GogArchiveStrings.Get("Family.Present", "Already present")
            : SelectedVariant.Restriction + "\n" + GogArchiveStrings.Get("Picker.ManualImport", "Check the offer again or download it from the GOG library and use Add local installer to select the file.");
    public bool ShowDownloadRestriction => DownloadRestriction != null;
    public string OpenGogLibraryLabel => GogArchiveStrings.Get("Picker.OpenWebsite", "Open GOG library");
    public IReadOnlyList<ProductOption> Products { get => _products; private set => SetProperty(ref _products, value); }
    public string ProductCount => string.Format(GogArchiveStrings.Get("Picker.ProductCount", "{0:N0} of {1:N0} products"),
        Products.Count, _catalog?.Comparison.AccountProducts.Count ?? 0);
    public IReadOnlyList<Variant> Variants { get => _variants; private set => SetProperty(ref _variants, value); }
    public IReadOnlyList<string> LocalInstallers
    {
        get => _localInstallers;
        private set
        {
            if (SetProperty(ref _localInstallers, value)) OnPropertyChanged(nameof(HasLocalInstallers));
        }
    }
    public bool HasLocalInstallers => LocalInstallers.Count > 0;
    public ProductOption? SelectedProduct
    {
        get => _selectedProduct;
        set
        {
            if (_refreshingProducts || _disposed || IsQueueing) return;
            var previous = _selectedProduct?.Product.Id;
            if (!SetProperty(ref _selectedProduct, value) || previous == value?.Product.Id)
                return;
            RefreshLocalInstallers();
            if (value != null)
                LoadProduct(value.Product.Id, _catalog, debounce: true);
            else
                ClearSelection();
        }
    }

    public Variant? SelectedVariant
    {
        get => _selectedVariant;
        set
        {
            if (SetProperty(ref _selectedVariant, value != null && Variants.Contains(value) ? value : null))
                Refresh();
        }
    }

    internal void OpenForProduct(string? id, GogArchiveOfferSnapshot? known)
    {
        if (known != null && !ReferenceEquals(_knownComparison?.Snapshot, known))
            _knownComparison = (known, known.Comparison.Variants.Where(variant => variant.Status is not
                (GogArchiveUpdateStatus.Current or GogArchiveUpdateStatus.NotOffered)).Select(variant => variant.ProductId)
                .ToHashSet(StringComparer.Ordinal));
        if (_disposed || IsQueueing || _loadCts != null && _requestedProductId == id ||
            id != null && SelectedProduct?.Product.Id == id && _offers != null)
            return;
        if (id != null)
        {
            // An explicit choice from the archive overview should remain selectable for other variants.
            if (HideArchivedGames && (_catalog ?? known)?.Comparison.AccountProducts.FirstOrDefault(product => product.Id == id)
                is { } product && CanHide(product, _catalog ?? known))
                SetProperty(ref _hideArchivedGames, false, nameof(HideArchivedGames));
            SetProperty(ref _search, string.Empty, nameof(Search));
            if (_catalog != null)
                FilterProducts(id);
        }
        LoadProduct(id, _catalog ?? known);
    }

    private void LoadProduct(string? id, GogArchiveOfferSnapshot? catalog, bool debounce = false)
    {
        CancelLoad();
        var request = new CancellationTokenSource();
        _loadCts = request;
        _requestedProductId = id;
        ClearOffers();
        Status = GogArchiveStrings.Get("Picker.Loading", "Loading GOG products and installer offers…");
        Refresh();
        LoadingTask = ReadOffersAsync(id, catalog, request, debounce);
    }

    private async Task ReadOffersAsync(string? id, GogArchiveOfferSnapshot? catalog, CancellationTokenSource request, bool debounce)
    {
        var ct = request.Token;
        try
        {
            GogArchiveOfferSnapshot? next = null;
            if (id != null && _loadedOffers.TryGetValue(id, out var cached))
            {
                var current = await _isCurrent(cached, ct);
                ct.ThrowIfCancellationRequested();
                if (current)
                    next = cached;
                else
                    _loadedOffers.Remove(id);
            }

            if (next == null)
            {
                if (debounce)
                    await Task.Delay(SelectionDelay, ct);
                next = await _load(id == null ? null : catalog, id, ct);
                ct.ThrowIfCancellationRequested();
                if (next?.Comparison.Status is GogArchiveComparisonStatus.Partial or GogArchiveComparisonStatus.Complete)
                {
                    if (!ReferenceEquals(_catalog?.Comparison.AccountGeneration, next.Comparison.AccountGeneration) ||
                        _catalog?.Settings != next.Settings)
                        _loadedOffers.Clear();
                    _catalog = next;
                    if (id != null && next.Comparison.Status == GogArchiveComparisonStatus.Complete &&
                        next.Comparison.AccountProducts.Any(product => product.Id == id))
                        _loadedOffers[id] = next;
                    FilterProducts(id);
                }
                else if (next == null || next.Comparison.Status is GogArchiveComparisonStatus.AccountChanged or
                         GogArchiveComparisonStatus.SignInRequired or GogArchiveComparisonStatus.ArchiveChanged)
                {
                    _catalog = null;
                    _loadedOffers.Clear();
                    FilterProducts(null);
                }
            }

            if (next?.Comparison.Status is GogArchiveComparisonStatus.Partial or GogArchiveComparisonStatus.Complete &&
                id != null && SelectedProduct?.Product.Id == id)
            {
                _offers = next;
                Variants = next.Comparison.Variants.Where(variant => variant.ProductId == id)
                    .OrderBy(variant => variant.Platform).ThenBy(variant => variant.Language, StringComparer.Ordinal)
                    .Select(variant => new Variant(variant)).ToArray();
                foreach (var variant in Variants) variant.RefreshPresence(_presence);
            }
            Status = next == null ? GogArchiveStrings.Get("Queue.DestinationUnavailable", "The archive destination needs review.")
                : GogArchiveStrings.Get("Comparison." + next.Comparison.Status, next.Comparison.Status.ToString());
            if (next?.Comparison.RetryAt is { } retry)
                Status += " · " + string.Format(GogArchiveStrings.Get("ComparisonRetryAfter", "Retry after {0:g}"), retry.ToLocalTime());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!ct.IsCancellationRequested)
                Status = GogArchiveStrings.Get("Comparison.Unavailable", "GOG metadata unavailable.");
        }
        finally
        {
            if (ReferenceEquals(_loadCts, request))
            {
                _loadCts = null;
                Refresh();
            }
            request.Dispose();
        }
    }

    private bool CancelLoad()
    {
        var previous = _loadCts;
        _loadCts = null;
        previous?.Cancel();
        return previous != null;
    }

    private void ClearSelection()
    {
        CancelLoad();
        ClearOffers();
        Status = string.Empty;
        Refresh();
    }

    private void ClearOffers()
    {
        _offers = null;
        Variants = [];
        SelectedVariant = null;
    }

    private void RefilterProducts()
    {
        var selected = SelectedProduct?.Product.Id;
        FilterProducts(selected);
        if (selected != null && SelectedProduct == null)
            ClearSelection();
    }

    private void FilterProducts(string? selected)
    {
        var source = _catalog?.Comparison.AccountProducts ?? [];
        var byId = source.ToDictionary(product => product.Id, StringComparer.Ordinal);
        var words = Search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var familiesWithMissingDlc = HideArchivedGames ? source.Where(product => product.BaseProductId != null && !_presence.AllComplete(product.Id))
            .Select(product => product.BaseProductId!).ToHashSet(StringComparer.Ordinal) : null;
        var products = source.Where(product => !HideArchivedGames || familiesWithMissingDlc!.Contains(product.Id) || !CanHide(product, _catalog))
            .Select(product => new GogArchiveInventoryViewModel.ImportProductOption(product,
                byId.GetValueOrDefault(product.BaseProductId ?? string.Empty), false, true))
            .Where(item => words.All(word => item.SearchText.Contains(word, StringComparison.CurrentCultureIgnoreCase)))
            .OrderBy(item => item.FamilyTitle, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.IsDlc).ThenBy(item => item.Label, StringComparer.CurrentCultureIgnoreCase)
            .Select(item => new ProductOption(item, StatusLabel(PresenceState(item.Product.Id)))).ToArray();
        _refreshingProducts = true;
        try
        {
            Products = products;
            SetProperty(ref _selectedProduct, products.FirstOrDefault(item => item.Product.Id == selected), nameof(SelectedProduct));
            OnPropertyChanged(nameof(ProductCount));
            RefreshLocalInstallers();
        }
        finally { _refreshingProducts = false; }
    }

    private GogArchivePresenceState PresenceState(string product)
    {
        if (!_presence.Available || _catalog is { } catalog && !_presence.Matches(catalog.Overview))
            return GogArchivePresenceState.Unassessable;
        var states = _presence[product].Select(set => set.State).ToHashSet();
        foreach (var state in new[] { GogArchivePresenceState.Incomplete, GogArchivePresenceState.Unassessable,
                     GogArchivePresenceState.Unknown, GogArchivePresenceState.Missing, GogArchivePresenceState.Complete })
            if (states.Contains(state)) return state;
        return GogArchivePresenceState.Missing;
    }

    private bool CanHide(GogArchiveProduct product, GogArchiveOfferSnapshot? catalog)
    {
        if (product.BaseProductId != null || !_presence.AllComplete(product.Id) ||
            catalog != null && !_presence.Matches(catalog.Overview))
            return false;
        var offers = _loadedOffers.GetValueOrDefault(product.Id) ?? catalog;
        if (_knownComparison is { } known && catalog != null && known.Snapshot.Settings == catalog.Settings &&
            ReferenceEquals(known.Snapshot.Comparison.AccountGeneration, catalog.Comparison.AccountGeneration) &&
            _presence.Matches(known.Snapshot.Overview) && known.NeedsReview.Contains(product.Id) && !_loadedOffers.ContainsKey(product.Id))
            return false;
        return offers == null || offers.Comparison.Variants.Where(variant => variant.ProductId == product.Id &&
            variant.Status != GogArchiveUpdateStatus.NotOffered)
            .All(variant => variant.Plan is { } plan && _presence.HasCompleteOffer(plan));
    }

    private void RefreshLocalInstallers()
    {
        if (SelectedProduct is not { } selected || _catalog is { } catalog && !_presence.Matches(catalog.Overview))
        {
            LocalInstallers = [];
            return;
        }
        LocalInstallers = _presence[selected.Product.Id].Where(set => set.File != null).Select(set =>
        {
            var name = string.Join(" · ", new[] { set.Platform?.ToString(), set.Language, set.Version, set.File }
                .Where(value => !string.IsNullOrEmpty(value)));
            var details = set.MissingParts is not { Count: > 0 } missing ? string.Empty : "\n" +
                string.Format(set.State == GogArchivePresenceState.Unknown
                    ? GogArchiveStrings.Get("Presence.PreviouslyObserved", "Previously observed, now missing: {0}")
                    : GogArchiveStrings.Get("Presence.MissingParts", "Missing: {0}"), string.Join(", ", missing));
            return $"{name}\n{StatusLabel(set.State)}{details}";
        }).ToArray();
    }

    private static string StatusLabel(GogArchivePresenceState state) => GogArchiveStrings.Get("Presence." + state, state.ToString());

    private bool IsPresent(GogArchiveUpdatePlan plan) => _offers is { } offers &&
        _presence.Matches(offers.Overview) && _presence.HasCompleteOffer(plan);

    private GogArchiveUpdatePlan? SelectedDownload =>
        SelectedVariant is { Plan: { } plan, IsObsolete: false } &&
        (!IsPresent(plan) || plan.BaseProductId == null &&
            _offers?.Comparison.AccountProducts.Any(product => product.BaseProductId == plan.ProductId) == true) ? plan : null;

    private async Task QueueAsync(CancellationToken ct)
    {
        if (_disposed || Busy || _offers is not { } offers || SelectedDownload is not { } plan ||
            plan.ProductId != SelectedProduct?.Product.Id)
            return;
        try
        {
            var result = await _queue(offers, plan, IsPresent(plan), ct);
            ct.ThrowIfCancellationRequested();
            if (result.Cancelled) return;
            Status = result.Added == 0 && result.Present == 0 && result.Pending == 0
                ? GogArchiveStrings.Get("Queue.DestinationUnavailable", "The archive destination or installer offer needs review.")
                : string.Format(GogArchiveStrings.Get("Family.QueueResult", "{0} installer sets queued · {1} already present · {2} already queued"),
                    result.Added, result.Present, result.Pending);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private void Refresh()
    {
        OnPropertyChanged(nameof(Busy));
        OnPropertyChanged(nameof(IsQueueing));
        OnPropertyChanged(nameof(QueueLabel));
        OnPropertyChanged(nameof(DownloadRestriction));
        OnPropertyChanged(nameof(ShowDownloadRestriction));
        ReloadCatalog.NotifyCanExecuteChanged();
        OpenGogLibrary.NotifyCanExecuteChanged();
        Queue.NotifyCanExecuteChanged();
        Cancel.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelLoad();
        Queue.Cancel();
        _loadedOffers.Clear();
    }

    public sealed class ProductOption
    {
        private readonly GogArchiveInventoryViewModel.ImportProductOption _option;

        internal ProductOption(GogArchiveInventoryViewModel.ImportProductOption option, string presence)
        {
            _option = option;
            Presence = presence;
        }

        internal GogArchiveProduct Product => _option.Product;
        public bool IsDlc => _option.IsDlc;
        public string Label => _option.Label;
        public string Details => _option.Details;
        public string Presence { get; }
    }

    public sealed class Variant : ViewModelBase
    {
        internal Variant(GogArchiveVariantComparison result)
        {
            ProviderStatus = result.Status;
            Plan = result.Plan?.Offer.GroupId is { Length: > 0 } ? result.Plan : null;
            Restriction = result.Plan != null && Plan == null ? GogArchiveStrings.Get("Picker.MissingGroup", "The installer group is missing a unique identifier.") :
                result.Problem is { } problem ? GogArchiveStrings.DescribeCheckProblem(problem) : DisplayStatus(result.Status);
            Name = $"{result.Platform} · {result.Language} · {result.CurrentVersion}".Trim(' ', '·');
            _status = DisplayStatus(result.Status);
        }
        internal GogArchiveUpdateStatus ProviderStatus { get; }
        internal GogArchiveUpdatePlan? Plan { get; }
        public string Name { get; }
        internal string Restriction { get; }
        private string _status;
        public string Status { get => _status; private set => SetProperty(ref _status, value); }
        internal bool IsObsolete { get; private set; }

        internal void RefreshPresence(GogArchivePresence presence)
        {
            if (!IsObsolete)
                Status = DisplayStatus(Plan is { } plan && presence.HasCompleteOffer(plan)
                    ? GogArchiveUpdateStatus.Current : ProviderStatus);
        }

        internal void Invalidate()
        {
            IsObsolete = true;
            Status = GogArchiveStrings.Get("Queue.DestinationUnavailable", "The installer offer needs review.");
        }

        private static string DisplayStatus(GogArchiveUpdateStatus status)
        {
            var display = GogArchiveInventoryViewModel.DisplayOfferStatus(status);
            return GogArchiveStrings.Get("Update." + display, display.ToString());
        }
    }
}
