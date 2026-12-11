using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed class GogInstallerPickerViewModel : ViewModelBase
{
    private readonly Func<GogArchiveOfferSnapshot?, string?, CancellationToken, Task<GogArchiveOfferSnapshot?>> _load;
    private readonly Func<GogArchiveOfferSnapshot, GogArchiveUpdatePlan, CancellationToken, Task<int>> _queue;
    private GogArchiveOfferSnapshot? _catalog;
    private GogArchiveOfferSnapshot? _offers;
    private string _search = string.Empty, _status = string.Empty;
    private IReadOnlyList<GogArchiveInventoryViewModel.ImportProductOption> _products = [];
    private IReadOnlyList<Variant> _variants = [];
    private GogArchiveInventoryViewModel.ImportProductOption? _selectedProduct;
    private Variant? _selectedVariant;

    internal GogInstallerPickerViewModel(
        Func<GogArchiveOfferSnapshot?, string?, CancellationToken, Task<GogArchiveOfferSnapshot?>> load,
        Func<GogArchiveOfferSnapshot, GogArchiveUpdatePlan, CancellationToken, Task<int>> queue)
    {
        _load = load;
        _queue = queue;
        Load = new AsyncRelayCommand<string>((id, ct) => LoadAsync(id, ct), _ => !Busy);
        Resolve = new AsyncRelayCommand(ct => LoadAsync(SelectedProduct?.Product.Id, ct), () => !Busy && SelectedProduct != null);
        Queue = new AsyncRelayCommand(QueueAsync, () => !Busy && _offers != null && SelectedVariant?.Plan != null);
        Cancel = new RelayCommand(() => { Load.Cancel(); Resolve.Cancel(); Queue.Cancel(); }, () => Busy);
        foreach (var command in Commands)
            command.PropertyChanged += (_, change) => { if (change.PropertyName == nameof(IAsyncRelayCommand.IsRunning)) Refresh(); };
    }

    private IAsyncRelayCommand[] Commands => [Load, Resolve, Queue];
    public IAsyncRelayCommand Load { get; }
    public IAsyncRelayCommand Resolve { get; }
    public IAsyncRelayCommand Queue { get; }
    public IRelayCommand Cancel { get; }
    public bool Busy => Commands.Any(command => command.IsRunning);
    public string Search
    {
        get => _search;
        set { if (SetProperty(ref _search, value ?? string.Empty)) FilterProducts(); }
    }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public IReadOnlyList<GogArchiveInventoryViewModel.ImportProductOption> Products { get => _products; private set => SetProperty(ref _products, value); }
    public IReadOnlyList<Variant> Variants { get => _variants; private set => SetProperty(ref _variants, value); }
    public GogArchiveInventoryViewModel.ImportProductOption? SelectedProduct
    {
        get => _selectedProduct;
        set
        {
            if (_selectedProduct?.Product.Id == value?.Product.Id)
            {
                SetProperty(ref _selectedProduct, value);
                return;
            }
            if (!SetProperty(ref _selectedProduct, value))
                return;
            _offers = null;
            Variants = [];
            SelectedVariant = null;
            Refresh();
        }
    }

    public Variant? SelectedVariant { get => _selectedVariant; set { if (SetProperty(ref _selectedVariant, value)) Refresh(); } }

    internal void OpenForProduct(string? id, GogArchiveOfferSnapshot? known)
    {
        if (!Load.CanExecute(id) || id != null && SelectedProduct?.Product.Id == id && _offers != null)
            return;
        if (id != null)
        {
            _catalog ??= known;
            Search = string.Empty;
        }
        Load.Execute(id);
    }

    private async Task LoadAsync(string? id, CancellationToken ct)
    {
        Status = GogArchiveStrings.Get("Picker.Loading", "Loading GOG products and installer offers…");
        _offers = null;
        Variants = [];
        SelectedVariant = null;
        try
        {
            var next = await _load(id == null ? null : _catalog, id, ct);
            ct.ThrowIfCancellationRequested();
            _catalog = next?.Comparison.Status is GogArchiveComparisonStatus.Partial or GogArchiveComparisonStatus.Complete ? next : null;
            FilterProducts(id);
            if (next != null && _catalog != null && id != null && SelectedProduct?.Product.Id == id)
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
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Status = GogArchiveStrings.Get("Cancelled", "Check cancelled.");
        }
    }

    private void FilterProducts(string? preferred = null)
    {
        var selected = preferred ?? SelectedProduct?.Product.Id;
        var source = _catalog?.Comparison.AccountProducts ?? [];
        var byId = source.ToDictionary(product => product.Id, StringComparer.Ordinal);
        var words = Search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        Products = source.Select(product => new GogArchiveInventoryViewModel.ImportProductOption(product,
            byId.GetValueOrDefault(product.BaseProductId ?? string.Empty), false, true))
            .Where(item => words.All(word => item.SearchText.Contains(word, StringComparison.CurrentCultureIgnoreCase)))
            .OrderBy(item => item.FamilyTitle, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.IsDlc).ThenBy(item => item.Label, StringComparer.CurrentCultureIgnoreCase).ToArray();
        SelectedProduct = Products.FirstOrDefault(item => item.Product.Id == selected);
    }

    private async Task QueueAsync(CancellationToken ct)
    {
        if (_offers is not { } offers || SelectedVariant?.Plan is not { } plan)
            return;
        try
        {
            // The picker requests a specific current package. Supersession belongs to the central update action.
            var count = await _queue(offers, plan with { Kind = GogArchivePlanKind.ArchiveCurrentOffer }, ct);
            Status = count == 0 ? GogArchiveStrings.Get("Queue.DestinationUnavailable", "The archive destination or installer offer needs review.")
                : string.Format(GogArchiveStrings.Get("Queue.Added", "{0} installer sets queued · {1} skipped"), count, 0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private void Refresh()
    {
        OnPropertyChanged(nameof(Busy));
        foreach (var command in Commands)
            command.NotifyCanExecuteChanged();
        Cancel.NotifyCanExecuteChanged();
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
