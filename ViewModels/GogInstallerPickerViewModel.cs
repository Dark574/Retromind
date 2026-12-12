using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed class GogInstallerPickerViewModel : ViewModelBase, IDisposable
{
    private static readonly TimeSpan SelectionDelay = TimeSpan.FromMilliseconds(160);
    private readonly Func<GogArchiveOfferSnapshot?, string?, CancellationToken, Task<GogArchiveOfferSnapshot?>> _load;
    private readonly Func<GogArchiveOfferSnapshot, GogArchiveUpdatePlan, CancellationToken, Task<int>> _queue;
    private readonly Func<GogArchiveOfferSnapshot, CancellationToken, Task<bool>> _isCurrent;
    private readonly Dictionary<string, GogArchiveOfferSnapshot> _loadedOffers = new(StringComparer.Ordinal);
    private GogArchiveOfferSnapshot? _catalog;
    private GogArchiveOfferSnapshot? _offers;
    private CancellationTokenSource? _loadCts;
    private string? _requestedProductId;
    private bool _refreshingProducts, _disposed;
    private bool _hideArchivedGames;
    private IReadOnlySet<string> _archivedGameIds = FrozenSet<string>.Empty;
    private string _search = string.Empty, _status = string.Empty;
    private IReadOnlyList<GogArchiveInventoryViewModel.ImportProductOption> _products = [];
    private IReadOnlyList<Variant> _variants = [];
    private GogArchiveInventoryViewModel.ImportProductOption? _selectedProduct;
    private Variant? _selectedVariant;

    internal GogInstallerPickerViewModel(
        Func<GogArchiveOfferSnapshot?, string?, CancellationToken, Task<GogArchiveOfferSnapshot?>> load,
        Func<GogArchiveOfferSnapshot, GogArchiveUpdatePlan, CancellationToken, Task<int>> queue,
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
        Queue = new AsyncRelayCommand(QueueAsync, () => !_disposed && !Busy && _offers != null && SelectedVariant?.Plan != null);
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
            if (change.PropertyName == nameof(IAsyncRelayCommand.IsRunning)) Refresh();
        };
    }

    public IRelayCommand ReloadCatalog { get; }
    public IAsyncRelayCommand Queue { get; }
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

    internal void SetArchivedGames(IReadOnlySet<string> productIds)
    {
        if (_disposed || _archivedGameIds.SetEquals(productIds)) return;
        _archivedGameIds = productIds;
        if (HideArchivedGames)
            RefilterProducts();
    }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public IReadOnlyList<GogArchiveInventoryViewModel.ImportProductOption> Products { get => _products; private set => SetProperty(ref _products, value); }
    public IReadOnlyList<Variant> Variants { get => _variants; private set => SetProperty(ref _variants, value); }
    public GogArchiveInventoryViewModel.ImportProductOption? SelectedProduct
    {
        get => _selectedProduct;
        set
        {
            if (_refreshingProducts || _disposed || IsQueueing) return;
            var previous = _selectedProduct?.Product.Id;
            if (!SetProperty(ref _selectedProduct, value) || previous == value?.Product.Id)
                return;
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
        if (_disposed || IsQueueing || _loadCts != null && _requestedProductId == id ||
            id != null && SelectedProduct?.Product.Id == id && _offers != null)
            return;
        if (id != null)
        {
            // An explicit choice from the archive overview should remain selectable for other variants.
            if (HideArchivedGames && _archivedGameIds.Contains(id) &&
                (_catalog ?? known)?.Comparison.AccountProducts.FirstOrDefault(product => product.Id == id)?.BaseProductId == null)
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
        var products = source.Select(product => new GogArchiveInventoryViewModel.ImportProductOption(product,
            byId.GetValueOrDefault(product.BaseProductId ?? string.Empty), false, true))
            .Where(item => !HideArchivedGames || item.IsDlc || !_archivedGameIds.Contains(item.Product.Id))
            .Where(item => words.All(word => item.SearchText.Contains(word, StringComparison.CurrentCultureIgnoreCase)))
            .OrderBy(item => item.FamilyTitle, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.IsDlc).ThenBy(item => item.Label, StringComparer.CurrentCultureIgnoreCase).ToArray();
        _refreshingProducts = true;
        try
        {
            Products = products;
            SetProperty(ref _selectedProduct, products.FirstOrDefault(item => item.Product.Id == selected), nameof(SelectedProduct));
        }
        finally { _refreshingProducts = false; }
    }

    private async Task QueueAsync(CancellationToken ct)
    {
        if (_disposed || Busy || _offers is not { } offers || SelectedVariant?.Plan is not { } plan ||
            plan.ProductId != SelectedProduct?.Product.Id)
            return;
        try
        {
            // The picker requests a specific current package. Supersession belongs to the central update action.
            var count = await _queue(offers, plan with { Kind = GogArchivePlanKind.ArchiveCurrentOffer }, ct);
            ct.ThrowIfCancellationRequested();
            Status = count == 0 ? GogArchiveStrings.Get("Queue.DestinationUnavailable", "The archive destination or installer offer needs review.")
                : string.Format(GogArchiveStrings.Get("Queue.Added", "{0} installer sets queued · {1} skipped"), count, 0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private void Refresh()
    {
        OnPropertyChanged(nameof(Busy));
        OnPropertyChanged(nameof(IsQueueing));
        ReloadCatalog.NotifyCanExecuteChanged();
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

    public sealed class Variant
    {
        internal Variant(GogArchiveVariantComparison result)
        {
            Plan = result.Plan?.Offer.GroupId is { Length: > 0 } ? result.Plan : null;
            Name = $"{result.Platform} · {result.Language} · {result.CurrentVersion}".Trim(' ', '·');
            Status = GogArchiveStrings.Get("Update." + result.Status, result.Status.ToString());
        }
        internal GogArchiveUpdatePlan? Plan { get; }
        public string Name { get; }
        public string Status { get; }
    }
}
